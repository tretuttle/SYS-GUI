using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SysinternalsHub.Models;
using SysinternalsHub.Services;
using Xunit;

namespace SysinternalsHub.Tests;

internal sealed record MockInboundRequest(long Id, string Type, JsonElement Data);

internal sealed class MockPipeConnection : IAsyncDisposable
{
    private readonly NamedPipeServerStream _stream;
    private readonly StreamReader _reader;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private int _disposed;

    public int ConnectionIndex { get; }

    public MockPipeConnection(NamedPipeServerStream stream, int connectionIndex)
    {
        _stream = stream;
        ConnectionIndex = connectionIndex;
        _reader = new StreamReader(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), detectEncodingFromByteOrderMarks: false, bufferSize: 8192, leaveOpen: true);
    }

    public bool IsConnected => Volatile.Read(ref _disposed) == 0 && _stream.IsConnected;

    public async Task<MockInboundRequest?> ReadRequestAsync(CancellationToken ct)
    {
        try
        {
            string? line = await _reader.ReadLineAsync(ct).ConfigureAwait(false);
            if (line is null) return null;

            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            long id = root.GetProperty("id").GetInt64();
            string type = root.GetProperty("type").GetString() ?? string.Empty;
            JsonElement data = root.TryGetProperty("data", out var d) ? d.Clone() : default;
            return new MockInboundRequest(id, type, data);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (ObjectDisposedException)
        {
            return null;
        }
    }

    public Task SendOkAsync(long re, object? data = null, CancellationToken ct = default)
    {
        object payload = new
        {
            re,
            ok = true,
            data = data ?? new { }
        };
        string json = JsonSerializer.Serialize(payload, RunnerProtocol.JsonOptions);
        return SendRawLineAsync(json, ct);
    }

    public Task SendErrorAsync(long re, string code, string message, CancellationToken ct = default)
    {
        object payload = new
        {
            re,
            ok = false,
            error = new { code, message }
        };
        string json = JsonSerializer.Serialize(payload, RunnerProtocol.JsonOptions);
        return SendRawLineAsync(json, ct);
    }

    public Task SendEventAsync(string type, object data, CancellationToken ct = default)
    {
        object payload = new
        {
            type,
            data
        };
        string json = JsonSerializer.Serialize(payload, RunnerProtocol.JsonOptions);
        return SendRawLineAsync(json, ct);
    }

    public async Task SendRawLineAsync(string line, CancellationToken ct = default)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(line + "\n");
        await SendRawBytesAsync(bytes, ct).ConfigureAwait(false);
    }

    public async Task SendRawBytesAsync(byte[] bytes, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_stream.IsConnected) return;
            await _stream.WriteAsync(bytes, 0, bytes.Length, ct).ConfigureAwait(false);
            await _stream.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public void Disconnect()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { if (_stream.IsConnected) _stream.Disconnect(); } catch { }
        try { _reader.Dispose(); } catch { }
        try { _stream.Dispose(); } catch { }
        try { _writeLock.Dispose(); } catch { }
    }

    public ValueTask DisposeAsync()
    {
        Disconnect();
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// In-process local Named Pipe mock server simulating SysHub.exe Runner IPC frames.
/// Runs inside the current test process so GetNamedPipeServerProcessId matches Environment.ProcessId.
/// </summary>
internal sealed class MockRunnerPipeServer : IAsyncDisposable
{
    private readonly Func<MockPipeConnection, CancellationToken, Task> _handler;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptTask;
    private readonly object _activeLock = new();
    private readonly List<Task> _clientTasks = new();
    private readonly List<MockPipeConnection> _activeConns = new();
    private NamedPipeServerStream? _pendingAcceptStream;
    private int _connectionCount;
    private int _disposed;

    public string PipeName { get; }
    public uint ServerPid => (uint)Environment.ProcessId;
    public int ConnectionCount => Volatile.Read(ref _connectionCount);

    public MockRunnerPipeServer(Func<MockPipeConnection, CancellationToken, Task> handler)
    {
        PipeName = $"syshub-xunit-{Environment.ProcessId}-{Guid.NewGuid():N}";
        _handler = handler;
        _acceptTask = Task.Run(AcceptLoopAsync);
    }

    public static async Task FlushEventsBarrierAsync(RunnerClient client, CancellationToken ct = default)
    {
        var reply = await client.SendRequestAsync("ping", new { }, ct).ConfigureAwait(false);
        Assert.True(reply.Ok, $"Event-flush barrier ping failed: {reply.Error?.Code} {reply.Error?.Message}");
    }

    public static object DefaultHelloPayload(
        int protocolVersion = RunnerProtocol.ProtocolVersion,
        uint? runnerPid = null,
        bool isElevated = false,
        HubSettings? settings = null,
        RunnerDiscoverySnapshot? catalog = null,
        RunnerHardwareInfo? hardware = null,
        bool? acquireActive = false)
    {
        return new
        {
            protocolVersion,
            runnerPid = runnerPid ?? (uint)Environment.ProcessId,
            role = "ui",
            isElevated,
            settings = settings ?? new HubSettings(),
            catalog = catalog ?? new RunnerDiscoverySnapshot(),
            hardware = hardware ?? new RunnerHardwareInfo
            {
                PhysicalMemoryGb = 32.0,
                LogicalCores = 16,
                ProcessorModel = "Test CPU"
            },
            acquireActive
        };
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = new NamedPipeServerStream(
                    PipeName,
                    PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous);
                lock (_activeLock)
                {
                    if (_cts.IsCancellationRequested)
                    {
                        server.Dispose();
                        return;
                    }
                    _pendingAcceptStream = server;
                }

                await server.WaitForConnectionAsync(_cts.Token).ConfigureAwait(false);

                lock (_activeLock)
                {
                    if (ReferenceEquals(_pendingAcceptStream, server))
                    {
                        _pendingAcceptStream = null;
                    }
                }

                int connIndex = Interlocked.Increment(ref _connectionCount);
                var conn = new MockPipeConnection(server, connIndex);
                server = null;

                var task = Task.Run(async () =>
                {
                    try
                    {
                        await _handler(conn, _cts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                    }
                    catch (IOException)
                    {
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                    finally
                    {
                        conn.Disconnect();
                    }
                });

                lock (_activeLock)
                {
                    _activeConns.Add(conn);
                    _clientTasks.Add(task);
                }
            }
            catch (OperationCanceledException)
            {
                server?.Dispose();
                return;
            }
            catch (ObjectDisposedException)
            {
                server?.Dispose();
                return;
            }
            catch
            {
                server?.Dispose();
                if (_cts.IsCancellationRequested) return;
                await Task.Delay(10).ConfigureAwait(false);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        try { _cts.Cancel(); } catch { }

        List<MockPipeConnection> conns;
        List<Task> tasks;
        NamedPipeServerStream? pending;
        lock (_activeLock)
        {
            pending = _pendingAcceptStream;
            _pendingAcceptStream = null;
            conns = new List<MockPipeConnection>(_activeConns);
            tasks = new List<Task>(_clientTasks);
        }

        try { pending?.Dispose(); } catch { }
        foreach (var c in conns)
        {
            c.Disconnect();
        }

        tasks.Add(_acceptTask);
        try
        {
            await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch
        {
        }

        _cts.Dispose();
    }
}
