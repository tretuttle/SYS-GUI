using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using SysinternalsHub.Models;
using SysinternalsHub.Services;
using Xunit;

namespace SysinternalsHub.Tests;

public sealed class UxWorkflowTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);

    private delegate Task RequestHandler(MockPipeConnection conn, MockInboundRequest request, CancellationToken ct);

    /// <summary>A connected client whose runner answers every request with ok unless the test handles that type.</summary>
    private sealed class FakeRunner : IAsyncDisposable
    {
        private readonly MockRunnerPipeServer _server;
        private readonly TaskCompletionSource<MockPipeConnection> _connection = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ConcurrentQueue<MockInboundRequest> Requests { get; } = new();
        public RunnerClient Client { get; }
        public RunnerHelloReply Hello { get; private set; } = null!;

        private FakeRunner(Func<int, object> helloFor, Dictionary<string, RequestHandler> handlers)
        {
            _server = new MockRunnerPipeServer(async (conn, ct) =>
            {
                var hello = await conn.ReadRequestAsync(ct);
                if (hello is null) return;
                await conn.SendOkAsync(hello.Id, helloFor(conn.ConnectionIndex), ct);
                _connection.TrySetResult(conn);
                while (await conn.ReadRequestAsync(ct) is { } request)
                {
                    Requests.Enqueue(request);
                    if (handlers.TryGetValue(request.Type, out var handler))
                    {
                        await handler(conn, request, ct);
                    }
                    else
                    {
                        await conn.SendOkAsync(request.Id, ct: ct);
                    }
                }
            });
            Client = new RunnerClient(_server.PipeName, _server.ServerPid);
        }

        public static FakeRunner Create(object? helloPayload = null, Dictionary<string, RequestHandler>? handlers = null)
            => Create(_ => helloPayload ?? MockRunnerPipeServer.DefaultHelloPayload(), handlers);

        /// <param name="helloFor">Takes the number of the connection. The first is 1.</param>
        public static FakeRunner Create(Func<int, object> helloFor, Dictionary<string, RequestHandler>? handlers = null)
            => new(helloFor, handlers ?? new());

        public static Task<FakeRunner> StartAsync(object? helloPayload = null, Dictionary<string, RequestHandler>? handlers = null)
            => Create(helloPayload, handlers).ConnectAsync();

        /// <param name="helloFor">Takes the number of the connection. The first is 1.</param>
        public static Task<FakeRunner> StartAsync(Func<int, object> helloFor, Dictionary<string, RequestHandler>? handlers = null)
            => Create(helloFor, handlers).ConnectAsync();

        public async Task<FakeRunner> ConnectAsync()
        {
            Hello = await Client.ConnectAndHelloAsync();
            return this;
        }

        public Task<MockPipeConnection> Connection => _connection.Task.WaitAsync(Patience);

        public int Count(string type) => Requests.Count(r => r.Type == type);

        public Task FlushAsync() => MockRunnerPipeServer.FlushEventsBarrierAsync(Client);

        public async Task DropConnectionAsync()
        {
            (await Connection).Disconnect();
            Assert.True(SpinWait.SpinUntil(() => Client.ConnectionState != RunnerConnectionState.Connected, Patience));
        }

        /// <summary>A flush does not wait for this: the answer to the start can be handled after the flush has returned.</summary>
        public static void WaitUntilRunning(InlineRunSession session)
            => Assert.True(SpinWait.SpinUntil(() => session.State == InlineRunState.Running, Patience));

        public async Task SendOutputAsync(InlineRunSession session, ulong seq, string text, string stream = "stdout")
            => await (await Connection).SendEventAsync(
                "run.output", new RunnerRunOutputEvent { RunId = session.RunId, Seq = seq, Stream = stream, Text = text });

        public async Task SendExitAsync(
            InlineRunSession session, int exitCode = 0, bool cancelled = false, bool timedOut = false, ulong durationMs = 10)
        {
            await (await Connection).SendEventAsync("run.exit", new RunnerRunExitEvent
            {
                RunId = session.RunId,
                ExitCode = exitCode,
                Cancelled = cancelled,
                TimedOut = timedOut,
                DurationMs = durationMs
            });
            await session.Completion.WaitAsync(Patience);
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _server.DisposeAsync();
        }
    }

    /// <summary>A page's copy of the console text, built only from what an attachment gives it.</summary>
    private sealed class ConsoleMirror
    {
        private readonly StringBuilder _text = new();
        public List<string> Appends { get; } = new();
        public List<InlineRunState> States { get; } = new();
        public InlineRunAttachment Attachment { get; }
        public string Text { get { lock (_text) return _text.ToString(); } }

        public ConsoleMirror(InlineRunSession session)
        {
            lock (_text)
            {
                Attachment = session.Attach(
                    output =>
                    {
                        lock (_text) _text.Append(output.Text).Remove(0, output.TrimmedChars);
                        Appends.Add(output.Text);
                    },
                    States.Add);
                _text.Append(Attachment.Output);
            }
        }
    }

    /// <summary>One thread that runs posted work in order and owns a synchronization context, as the app's UI thread does.</summary>
    private sealed class FakeUiThread : SynchronizationContext
    {
        private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _posted = new();
        private readonly Thread _thread;

        public FakeUiThread()
        {
            _thread = new Thread(() =>
            {
                SetSynchronizationContext(this);
                foreach (var (callback, state) in _posted.GetConsumingEnumerable()) callback(state);
            })
            { IsBackground = true };
            _thread.Start();
        }

        public bool IsCurrent => Thread.CurrentThread == _thread;

        public override void Post(SendOrPostCallback callback, object? state) => _posted.Add((callback, state));

        /// <summary>Blocks this thread until something else is waiting for it.</summary>
        public void StayBusyUntilWorkIsPosted() => Assert.True(SpinWait.SpinUntil(() => _posted.Count > 0, Patience));

        public Task<T> InvokeAsync<T>(Func<T> work)
        {
            var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            Post(_ =>
            {
                try { done.SetResult(work()); }
                catch (Exception ex) { done.SetException(ex); }
            }, null);
            return done.Task.WaitAsync(Patience);
        }
    }

    /// <summary>Holds a blocking call, such as a read from a dead share, until the test opens it.</summary>
    private sealed class Gate
    {
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _opened = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Reached => _reached.Task.WaitAsync(Patience);

        /// <summary>Throws when the test does not open the gate in time, for example because this call blocks the test itself.</summary>
        public void Pass()
        {
            _reached.TrySetResult();
            if (!_opened.Task.Wait(Patience)) throw new TimeoutException("The test did not open the gate.");
        }

        public void Open() => _opened.TrySetResult();
    }

    /// <summary>Keeps the client reconnecting, because the runner hangs up on every later hello.</summary>
    private static object OnlyTheFirstConnectionWorks(int connection)
        => connection == 1 ? MockRunnerPipeServer.DefaultHelloPayload() : throw new IOException("The runner hung up.");

    /// <summary>Holds everything that is posted to it until the test releases it.</summary>
    private sealed class HeldContext : SynchronizationContext
    {
        public TaskCompletionSource Release { get; } = new();
        public override void Post(SendOrPostCallback d, object? state) => Release.Task.ContinueWith(_ => d(state), TaskScheduler.Default);
    }

    private static ToolInfo MakeTool(string id = "pslist", string? path = null) => new()
    {
        Id = id,
        DisplayName = id,
        ExecutableName = $"{id}.exe",
        FullExecutablePath = path ?? $@"C:\Tools\{id}.exe",
        IsInstalled = true
    };

    [Fact]
    public async Task InlineSession_CollectsWhileNoPageListens_AndReattachMissesNothing()
    {
        await using var runner = await FakeRunner.StartAsync();
        var launcher = new ToolLauncherService(runner.Client);

        var session = launcher.StartInlineRun(MakeTool("procdump"), " -ma  \"my app.exe\" ").Session!;
        var firstPage = new ConsoleMirror(session);
        await runner.SendOutputAsync(session, 1, "one\n");
        await runner.FlushAsync();
        firstPage.Attachment.Dispose();
        await runner.SendOutputAsync(session, 2, "two\n");
        await runner.FlushAsync();

        Assert.Equal("one\n", firstPage.Text);
        Assert.Equal(" -ma  \"my app.exe\" ", runner.Requests.Single(r => r.Type == "run.start").Data.GetProperty("arguments").GetString());

        var found = launcher.GetInlineRunSession("PROCDUMP")!;
        var secondPage = new ConsoleMirror(found);
        Assert.Equal("one\ntwo\n", secondPage.Attachment.Output);
        Assert.Equal(InlineRunState.Running, secondPage.Attachment.State);
        Assert.Equal(" -ma  \"my app.exe\" ", found.Arguments);
        Assert.Null(found.ExitCode);
        Assert.Null(found.Duration);

        await runner.SendOutputAsync(session, 3, "three\n");
        await runner.SendExitAsync(session, exitCode: 3, durationMs: 1234);

        Assert.Equal(new[] { "three\n" }, secondPage.Appends);
        Assert.Equal(new[] { InlineRunState.Completed }, secondPage.States);
        Assert.Equal("one\ntwo\nthree\n", secondPage.Text);
        Assert.Equal("one\ntwo\nthree\n", found.Output);
        Assert.Equal(
            new InlineRunResult(3, TimedOut: false, Cancelled: false, DurationMs: 1234, InlineRunState.Completed),
            await found.Completion);
        Assert.Equal(3, found.ExitCode);
        Assert.Equal(TimeSpan.FromMilliseconds(1234), found.Duration);
        await runner.FlushAsync();
        Assert.Equal(0, runner.Count("run.cancel"));
    }

    [Fact]
    public async Task InlineSession_RefusesToStartOverARunningRun_AndReplacesAFinishedOne()
    {
        await using var runner = await FakeRunner.StartAsync();
        var launcher = new ToolLauncherService(runner.Client);
        var tool = MakeTool();

        var first = launcher.StartInlineRun(tool, "-t").Session!;
        await runner.SendOutputAsync(first, 1, "first");
        await runner.FlushAsync();

        var refused = launcher.StartInlineRun(tool, "-m");
        Assert.False(refused.Started);
        Assert.Same(first, refused.Session);
        Assert.Contains("pslist is still running", refused.RefusalMessage);
        Assert.True(launcher.StartInlineRun(MakeTool("handle"), "").Started);
        await runner.FlushAsync();
        Assert.Equal(2, runner.Count("run.start"));
        Assert.Equal(InlineRunState.Running, first.State);
        Assert.Equal("first", first.Output);

        await runner.SendExitAsync(first);
        var second = launcher.StartInlineRun(tool, "-m");
        Assert.True(second.Started);
        Assert.Same(second.Session, launcher.GetInlineRunSession("pslist"));
        Assert.Equal("-m", second.Session!.Arguments);
        Assert.Empty(second.Session.Output);
    }

    [Theory]
    [InlineData("", 256 * 1024)]
    [InlineData("!", 256 * 1024 - 1)]
    public async Task InlineSession_CapsOutputWithoutSplittingASurrogatePair(string lastChar, int expectedLength)
    {
        await using var runner = await FakeRunner.StartAsync();
        var session = new ToolLauncherService(runner.Client).StartInlineRun(MakeTool(), "").Session!;
        var page = new ConsoleMirror(session);
        string emoji = string.Concat(Enumerable.Repeat("🚀", 70_000));
        string everything = emoji + emoji + lastChar;

        await runner.SendOutputAsync(session, 1, emoji);
        await runner.FlushAsync();
        Assert.False(session.IsOutputTruncated);
        Assert.Equal(emoji, session.Output);

        await runner.SendOutputAsync(session, 2, emoji + lastChar);
        await runner.FlushAsync();

        Assert.True(session.IsOutputTruncated);
        Assert.Equal(everything[^expectedLength..], session.Output);
        Assert.True(char.IsHighSurrogate(session.Output[0]));
        Assert.Equal(session.Output, page.Text);
        Assert.False(page.Attachment.IsOutputTruncated);
        var latePage = new ConsoleMirror(session);
        Assert.Equal(session.Output, latePage.Text);
        Assert.True(latePage.Attachment.IsOutputTruncated);
    }

    [Fact]
    public async Task InlineSession_CapDropsTheRestOfALineItCutsInto()
    {
        await using var runner = await FakeRunner.StartAsync();
        var session = new ToolLauncherService(runner.Client).StartInlineRun(MakeTool(), "").Session!;

        await runner.SendOutputAsync(session, 1, new string('a', 100) + "\n" + new string('b', 256 * 1024 - 50));
        await runner.FlushAsync();

        Assert.Equal(new string('b', 256 * 1024 - 50), session.Output);
    }

    [Fact]
    public async Task InlineSession_OrdersOutputBySequence_AndKeepsWhatFollowsALostChunk()
    {
        await using var runner = await FakeRunner.StartAsync();
        var session = new ToolLauncherService(runner.Client).StartInlineRun(MakeTool(), "").Session!;
        var page = new ConsoleMirror(session);
        var streams = new List<string>();
        session.Attach(output => streams.Add(output.Stream), _ => { });

        await runner.SendOutputAsync(session, 0, "zero ");
        await runner.SendOutputAsync(session, 3, "three ", stream: "stderr");
        await runner.SendOutputAsync(session, 1, "one ");
        await runner.SendOutputAsync(session, 1, "duplicate ");
        await runner.FlushAsync();
        Assert.Equal("one ", page.Text);

        await runner.SendOutputAsync(session, 2, "two ");
        await runner.SendOutputAsync(session, 5, "five");
        await runner.FlushAsync();
        Assert.Equal("one two three ", page.Text);

        await runner.SendExitAsync(session);
        Assert.Equal("one two three five", page.Text);
        Assert.Equal("one two three five", session.Output);
        Assert.Equal(new[] { "stdout", "stdout", "stderr", "stdout" }, streams);
    }

    [Fact]
    public async Task InlineSession_ShowsOutputAgain_Once256ChunksWaitBehindALostOne()
    {
        await using var runner = await FakeRunner.StartAsync();
        var session = new ToolLauncherService(runner.Client).StartInlineRun(MakeTool(), "").Session!;
        var page = new ConsoleMirror(session);
        string afterTheLostOne = string.Concat(Enumerable.Range(3, 256).Select(seq => $"{seq},"));

        await runner.SendOutputAsync(session, 1, "1,");
        for (ulong seq = 3; seq <= 257; seq++) await runner.SendOutputAsync(session, seq, $"{seq},");
        await runner.FlushAsync();
        Assert.Equal("1,", page.Text);

        await runner.SendOutputAsync(session, 258, "258,");
        await runner.FlushAsync();
        Assert.Equal("1," + afterTheLostOne, page.Text);

        await runner.SendOutputAsync(session, 2, "too late,");
        await runner.SendOutputAsync(session, 259, "259,");
        await runner.FlushAsync();
        Assert.Equal("1," + afterTheLostOne + "259,", page.Text);
        Assert.Equal(page.Text, session.Output);
    }

    [Fact]
    public async Task InlineSession_AttachLosesNothingAndRepeatsNothing_WhileOutputArrives()
    {
        const int chunksPerRound = 100;
        await using var runner = await FakeRunner.StartAsync();
        var session = new ToolLauncherService(runner.Client).StartInlineRun(MakeTool(), "").Session!;
        var connection = await runner.Connection;
        string sent = string.Empty;

        for (int round = 0; round < 30; round++)
        {
            var chunks = Enumerable.Range(round * chunksPerRound + 1, chunksPerRound).ToList();
            string frames = string.Concat(chunks.Select(seq => JsonSerializer.Serialize(new
            {
                type = "run.output",
                data = new RunnerRunOutputEvent { RunId = session.RunId, Seq = (ulong)seq, Text = $"{seq}\n" }
            }, RunnerProtocol.JsonOptions) + "\n"));
            sent += string.Concat(chunks.Select(seq => $"{seq}\n"));

            async Task SendAllAsync()
            {
                await connection.SendRawBytesAsync(Encoding.UTF8.GetBytes(frames));
                await runner.FlushAsync();
            }
            var allArrived = SendAllAsync();
            var pages = new List<ConsoleMirror>();
            do
            {
                pages.Add(new ConsoleMirror(session));
            }
            while (!allArrived.IsCompleted && pages.Count < 300);
            await allArrived;

            Assert.All(pages, page => Assert.Equal(sent, page.Text));
            pages.ForEach(page => page.Attachment.Dispose());
        }
    }

    [Fact]
    public async Task InlineSession_EndsInOrder_LastOutputThenFinalStateThenCompletion()
    {
        await using var runner = await FakeRunner.StartAsync();
        var session = new ToolLauncherService(runner.Client).StartInlineRun(MakeTool(), "").Session!;
        FakeRunner.WaitUntilRunning(session);
        var heard = new List<string>();
        session.Attach(
            output => heard.Add(output.Text),
            state => heard.Add($"{state}, completion is {(session.Completion.IsCompleted ? "done" : "pending")}"));

        await runner.SendOutputAsync(session, 2, "behind a lost chunk");
        await runner.SendExitAsync(session);

        Assert.Equal(new[] { "behind a lost chunk", "Completed, completion is pending" }, heard);
    }

    [Fact]
    public async Task InlineSession_KeepsItsFirstEnding_WhenTheStartIsRefusedAfterTheExit()
    {
        var pageIsAttached = new TaskCompletionSource();
        await using var runner = await FakeRunner.StartAsync(handlers: new()
        {
            ["run.start"] = async (conn, request, ct) =>
            {
                await pageIsAttached.Task;
                string runId = request.Data.GetProperty("runId").GetString()!;
                await conn.SendEventAsync("run.exit", new RunnerRunExitEvent { RunId = runId, ExitCode = 7 }, ct);
                await conn.SendErrorAsync(request.Id, "run_failed", "no", ct);
            }
        });
        var session = new ToolLauncherService(runner.Client).StartInlineRun(MakeTool(), "").Session!;
        var page = new ConsoleMirror(session);
        pageIsAttached.SetResult();

        await session.Completion.WaitAsync(Patience);
        for (int i = 0; i < 3; i++) await runner.FlushAsync();

        Assert.Equal(new[] { InlineRunState.Running, InlineRunState.Completed }, page.States);
        Assert.Equal(7, session.ExitCode);
    }

    [Fact]
    public async Task InlineSession_SendsNoCancel_ForARunThatNeverStarted()
    {
        var cancelIsWaiting = new TaskCompletionSource();
        await using var runner = await FakeRunner.StartAsync(handlers: new()
        {
            ["run.start"] = async (conn, request, ct) =>
            {
                await cancelIsWaiting.Task;
                await conn.SendErrorAsync(request.Id, "eula_required", "Accept the EULA first.", ct);
            }
        });
        var launcher = new ToolLauncherService(runner.Client);
        var session = launcher.StartInlineRun(MakeTool(), "").Session!;
        Assert.True(launcher.CancelInlineRun("pslist"));
        cancelIsWaiting.SetResult();

        Assert.Equal(InlineRunState.Failed, (await session.Completion.WaitAsync(Patience)).FinalState);
        Assert.False(await session.StartAcknowledged.WaitAsync(Patience));
        for (int i = 0; i < 3; i++) await runner.FlushAsync();
        Assert.Equal(0, runner.Count("run.cancel"));
    }

    [Fact]
    public async Task InlineSession_CanRunAgainAfterARefusedStart_AndReportsATimeLimit()
    {
        int starts = 0;
        await using var runner = await FakeRunner.StartAsync(handlers: new()
        {
            ["run.start"] = (conn, request, ct) => ++starts == 1
                ? conn.SendErrorAsync(request.Id, "eula_required", "Accept the EULA first.", ct)
                : conn.SendOkAsync(request.Id, ct: ct)
        });
        var launcher = new ToolLauncherService(runner.Client);

        var refused = await launcher.StartInlineRun(MakeTool(), "").Session!.Completion.WaitAsync(Patience);
        Assert.Equal(InlineRunState.Failed, refused.FinalState);
        Assert.Equal("eula_required", refused.ErrorCode);

        var session = launcher.StartInlineRun(MakeTool(), "-accepteula").Session!;
        await runner.SendExitAsync(session, exitCode: -1, timedOut: true, durationMs: 60_000);
        Assert.Equal(InlineRunState.TimedOut, session.State);
        Assert.True(session.Result!.TimedOut);
        Assert.Null(session.ExitCode);
        Assert.Equal(TimeSpan.FromMinutes(1), session.Duration);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InlineSession_AsksTheRunnerToStopARun_WhoseStartWasNotConfirmedInTime(bool runnerKnowsTheRun)
    {
        var pageIsAttached = new TaskCompletionSource();
        var askedToStop = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var runner = await FakeRunner.StartAsync(handlers: new()
        {
            ["run.start"] = async (conn, request, ct) =>
            {
                await pageIsAttached.Task;
                await conn.SendErrorAsync(request.Id, "timeout", "Request 'run.start' timed out after 10s.", ct);
            },
            ["run.cancel"] = async (conn, request, ct) =>
            {
                await (runnerKnowsTheRun
                    ? conn.SendOkAsync(request.Id, new { cancelled = true }, ct)
                    : conn.SendErrorAsync(request.Id, "not_found", "The run was not registered.", ct));
                askedToStop.TrySetResult(request.Data.GetProperty("runId").GetString());
            }
        });
        var session = new ToolLauncherService(runner.Client).StartInlineRun(MakeTool(), "").Session!;
        var page = new ConsoleMirror(session);
        pageIsAttached.SetResult();

        var result = await session.Completion.WaitAsync(Patience);
        Assert.Equal(session.RunId, await askedToStop.Task.WaitAsync(Patience));
        await runner.FlushAsync();

        Assert.Equal(InlineRunState.OutcomeUnknown, result.FinalState);
        Assert.Equal("timeout", result.ErrorCode);
        Assert.Contains("might still be running", result.ErrorMessage);
        Assert.DoesNotContain("run.start", result.ErrorMessage);
        Assert.Contains(App.RecordedUiErrors, line => line.Contains(session.RunId) && line.Contains("'run.start' timed out"));
        Assert.False(result.Cancelled);
        Assert.Null(session.Duration);
        Assert.Equal(new[] { InlineRunState.OutcomeUnknown }, page.States);
        Assert.Equal(1, runner.Count("run.cancel"));
        Assert.Equal(1, runner.Count("run.start"));
        Assert.Equal(RunnerConnectionState.Connected, runner.Client.ConnectionState);
    }

    [Fact]
    public async Task InlineSession_OutcomeIsUnknown_WhenThePipeClosesDuringTheStart()
    {
        // RunnerClient answers "io_error" when the pipe closes between its write and its flush. The runner can have the request by then.
        await using var runner = await FakeRunner.StartAsync(handlers: new()
        {
            ["run.start"] = (conn, request, ct) => conn.SendErrorAsync(request.Id, "io_error", "Cannot access a closed pipe.", ct)
        });
        var session = new ToolLauncherService(runner.Client).StartInlineRun(MakeTool(), "").Session!;

        var result = await session.Completion.WaitAsync(Patience);
        Assert.Equal(InlineRunState.OutcomeUnknown, result.FinalState);
        Assert.DoesNotContain("closed pipe", result.ErrorMessage);
        Assert.Contains(App.RecordedUiErrors, line => line.Contains(session.RunId) && line.Contains("closed pipe"));
    }

    [Fact]
    public async Task InlineSession_OutcomeIsUnknown_WhenTheClientClosesDuringTheStart()
    {
        await using var runner = await FakeRunner.StartAsync(handlers: new() { ["run.start"] = (_, _, _) => Task.CompletedTask });
        var session = new ToolLauncherService(runner.Client).StartInlineRun(MakeTool(), "").Session!;
        Assert.True(SpinWait.SpinUntil(() => runner.Count("run.start") == 1, Patience));

        runner.Client.Close();

        Assert.Equal(InlineRunState.OutcomeUnknown, (await session.Completion.WaitAsync(Patience)).FinalState);
    }

    [Fact]
    public async Task InlineSession_ReportsARefusedStartOnTheUiThread()
    {
        var pageIsAttached = new TaskCompletionSource();
        await using var runner = await FakeRunner.StartAsync(handlers: new()
        {
            ["run.start"] = async (conn, request, ct) =>
            {
                await pageIsAttached.Task;
                await conn.SendErrorAsync(request.Id, "eula_required", "Accept the EULA first.", ct);
            }
        });
        var launcher = new ToolLauncherService(runner.Client);
        var ui = new FakeUiThread();
        var heard = new ConcurrentQueue<(InlineRunState State, bool OnUi)>();

        var session = await ui.InvokeAsync(() =>
        {
            var started = launcher.StartInlineRun(MakeTool(), "").Session!;
            started.Attach(_ => { }, state => heard.Enqueue((state, ui.IsCurrent)));
            return started;
        });
        pageIsAttached.SetResult();
        await session.Completion.WaitAsync(Patience);

        Assert.Equal(new[] { (InlineRunState.Failed, true) }, heard);
    }

    [Fact]
    public async Task InlineSession_CancelWaitsForTheStart_AndEndsUnconfirmedOnTheUiThread_WhenNoExitComes()
    {
        var confirmStart = new TaskCompletionSource();
        await using var runner = await FakeRunner.StartAsync(handlers: new()
        {
            ["run.start"] = (conn, request, ct) =>
            {
                _ = confirmStart.Task.ContinueWith(_ => conn.SendOkAsync(request.Id, ct: ct), TaskScheduler.Default);
                return Task.CompletedTask;
            }
        });
        var launcher = new ToolLauncherService(runner.Client);
        var ui = new FakeUiThread();
        var heard = new ConcurrentQueue<(InlineRunState State, bool OnUi)>();
        var session = await ui.InvokeAsync(() =>
        {
            var started = launcher.StartInlineRun(MakeTool(), "").Session!;
            started.Attach(_ => { }, state => heard.Enqueue((state, ui.IsCurrent)));
            Assert.True(launcher.CancelInlineRun("pslist"));
            return started;
        });
        await runner.FlushAsync();
        Assert.Equal(InlineRunState.Cancelling, session.State);
        Assert.Equal(0, runner.Count("run.cancel"));

        confirmStart.SetResult();
        var result = await session.Completion.WaitAsync(Patience);

        Assert.Equal(1, runner.Count("run.cancel"));
        Assert.Equal(InlineRunState.CancelUnconfirmed, result.FinalState);
        Assert.Equal("cancel_unconfirmed", result.ErrorCode);
        Assert.False(result.Cancelled);
        Assert.Equal(new[] { (InlineRunState.Cancelling, true), (InlineRunState.CancelUnconfirmed, true) }, heard);
    }

    [Theory]
    [InlineData("timeout", "Request 'run.cancel' timed out after 10s.")]
    [InlineData("not_found", "The run was not registered.")]
    public async Task InlineSession_SaysTheToolMightStillRun_WhenTheCancelIsNotConfirmed(string code, string rawText)
    {
        await using var runner = await FakeRunner.StartAsync(handlers: new()
        {
            ["run.cancel"] = (conn, request, ct) => conn.SendErrorAsync(request.Id, code, rawText, ct)
        });
        var launcher = new ToolLauncherService(runner.Client);
        var session = launcher.StartInlineRun(MakeTool(), "").Session!;
        Assert.True(launcher.CancelInlineRun("pslist"));

        var result = await session.Completion.WaitAsync(Patience);
        Assert.Equal(InlineRunState.CancelUnconfirmed, result.FinalState);
        Assert.Contains("might still be running", result.ErrorMessage);
        Assert.DoesNotContain(rawText, result.ErrorMessage);
        Assert.Contains(App.RecordedUiErrors, line => line.Contains(session.RunId) && line.Contains(rawText));
    }

    [Fact]
    public async Task InlineSession_KeepsTheLastRun_WhenOneIsStartedWhileReconnecting()
    {
        await using var runner = await FakeRunner.StartAsync(OnlyTheFirstConnectionWorks);
        var launcher = new ToolLauncherService(runner.Client);
        var last = launcher.StartInlineRun(MakeTool(), "").Session!;
        await runner.SendOutputAsync(last, 1, "the last output");
        await runner.SendExitAsync(last);
        await runner.DropConnectionAsync();

        var start = launcher.StartInlineRun(MakeTool(), "-t");

        Assert.False(start.Started);
        Assert.Null(start.Session);
        Assert.Contains("nothing was started", start.RefusalMessage);
        Assert.Equal("the last output", launcher.GetInlineRunSession("pslist")?.Output);
        Assert.Equal(InlineRunState.Completed, last.State);
        Assert.Equal(1, runner.Count("run.start"));
    }

    [Fact]
    public async Task InlineSession_GoesOn_WhenAPageThrowsAsItHearsThatTheToolIsRunning()
    {
        var pageIsAttached = new TaskCompletionSource();
        await using var runner = await FakeRunner.StartAsync(handlers: new()
        {
            ["run.start"] = async (conn, request, ct) =>
            {
                await pageIsAttached.Task;
                await conn.SendOkAsync(request.Id, ct: ct);
            }
        });
        var session = new ToolLauncherService(runner.Client).StartInlineRun(MakeTool(), "").Session!;
        session.Attach(_ => { }, _ => throw new InvalidOperationException("page is gone"));
        pageIsAttached.SetResult();

        FakeRunner.WaitUntilRunning(session);
        await runner.SendOutputAsync(session, 1, "still going");
        await runner.SendExitAsync(session, exitCode: 3);

        Assert.Equal("still going", session.Output);
        Assert.Equal(3, session.ExitCode);
    }

    [Fact]
    public async Task InlineSession_IsCancelled_WhenAPageThrowsAsItHearsAboutTheCancel()
    {
        await using var runner = await FakeRunner.StartAsync();
        var launcher = new ToolLauncherService(runner.Client);
        var session = launcher.StartInlineRun(MakeTool(), "").Session!;
        FakeRunner.WaitUntilRunning(session);
        session.Attach(_ => { }, _ => throw new InvalidOperationException("page is gone"));

        Assert.True(launcher.CancelInlineRun("pslist"));

        Assert.True(SpinWait.SpinUntil(() => runner.Count("run.cancel") == 1, Patience));
    }

    [Fact]
    public async Task InlineSession_TellsTheOtherPagesAndCompletes_WhenOnePageThrows()
    {
        await using var runner = await FakeRunner.StartAsync();
        var session = new ToolLauncherService(runner.Client).StartInlineRun(MakeTool(), "").Session!;
        FakeRunner.WaitUntilRunning(session);
        session.Attach(
            _ => throw new InvalidOperationException($"output of {session.RunId}"),
            _ => throw new InvalidOperationException($"state of {session.RunId}"));
        var otherPage = new ConsoleMirror(session);

        await runner.SendOutputAsync(session, 1, "for everyone");
        await runner.SendExitAsync(session);

        Assert.Equal("for everyone", otherPage.Text);
        Assert.Equal(new[] { InlineRunState.Completed }, otherPage.States);
        Assert.Contains(App.RecordedUiErrors, line => line.Contains($"output of {session.RunId}"));
        Assert.Contains(App.RecordedUiErrors, line => line.Contains($"state of {session.RunId}"));
    }

    [Fact]
    public async Task InlineSession_SurvivesALateNotice_ThatAnEarlierConnectionDropped()
    {
        await using var runner = await FakeRunner.StartAsync();
        var launcher = new ToolLauncherService(runner.Client);
        long firstConnection = runner.Client.ConnectionEpoch;
        var reconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runner.Client.ReconnectCompleted += _ => reconnected.TrySetResult();
        (await runner.Connection).Disconnect();
        await reconnected.Task.WaitAsync(Patience);
        var session = launcher.StartInlineRun(MakeTool(), "").Session!;

        // The app queues this notice for the UI thread, so a run on the next connection can start before it is handled.
        var notice = typeof(RunnerClient).GetField(nameof(RunnerClient.DisconnectedWithEpoch), BindingFlags.Instance | BindingFlags.NonPublic)!;
        var handle = (Action<long>?)notice.GetValue(runner.Client);
        handle?.Invoke(firstConnection);
        Assert.False(session.IsFinished);

        handle?.Invoke(runner.Client.ConnectionEpoch);
        Assert.Equal(InlineRunState.OutcomeUnknown, session.State);
    }

    [Fact]
    public async Task InlineSession_SendsNothingMoreToAPage_ThatDetachesDuringABatch()
    {
        await using var runner = await FakeRunner.StartAsync();
        var session = new ToolLauncherService(runner.Client).StartInlineRun(MakeTool(), "").Session!;
        FakeRunner.WaitUntilRunning(session);
        var (leaver, neighbor) = (new List<string>(), new List<string>());
        InlineRunAttachment leaverAttachment = null!, neighborAttachment = null!;
        leaverAttachment = session.Attach(
            output =>
            {
                leaver.Add(output.Text);
                leaverAttachment.Dispose();
                neighborAttachment.Dispose();
            },
            state => leaver.Add($"{state}"));
        neighborAttachment = session.Attach(output => neighbor.Add(output.Text), state => neighbor.Add($"{state}"));
        var stayer = new ConsoleMirror(session);

        await runner.SendOutputAsync(session, 2, "two ");
        await runner.SendOutputAsync(session, 3, "three ");
        await runner.SendExitAsync(session);

        Assert.Equal(new[] { "two " }, leaver);
        Assert.Empty(neighbor);
        Assert.Equal("two three ", stayer.Text);
        Assert.Equal(new[] { InlineRunState.Completed }, stayer.States);
    }

    [Fact]
    public async Task InlineSession_StopsOnlyOnCancel_AndClearsOnlyWhenFinished()
    {
        await using var runner = await FakeRunner.StartAsync();
        var launcher = new ToolLauncherService(runner.Client);
        var tool = MakeTool();
        var session = launcher.StartInlineRun(tool, "").Session!;
        var page = new ConsoleMirror(session);
        await runner.SendOutputAsync(session, 1, "partial");
        await runner.FlushAsync();

        Assert.False(launcher.ClearInlineRun("pslist"));
        Assert.Same(session, launcher.GetInlineRunSession("pslist"));

        Assert.True(launcher.CancelInlineRun("pslist"));
        Assert.Equal(InlineRunState.Cancelling, session.State);
        Assert.False(launcher.CancelInlineRun("pslist"));
        Assert.False(launcher.StartInlineRun(tool, "").Started);
        Assert.False(launcher.ClearInlineRun("pslist"));

        await runner.SendExitAsync(session, exitCode: -1, cancelled: true);
        await runner.FlushAsync();
        Assert.Equal(1, runner.Count("run.cancel"));
        Assert.Equal(new[] { InlineRunState.Cancelling, InlineRunState.Cancelled }, page.States.TakeLast(2));
        Assert.True(session.Result!.Cancelled);
        Assert.Null(session.Result.ErrorCode);
        Assert.Null(session.ExitCode);
        Assert.Equal("partial", session.Output);
        Assert.Equal(1, runner.Count("run.start"));

        Assert.False(launcher.CancelInlineRun("pslist"));
        Assert.True(launcher.ClearInlineRun("pslist"));
        Assert.Null(launcher.GetInlineRunSession("pslist"));
        Assert.False(launcher.ClearInlineRun("pslist"));
    }

    [Fact]
    public async Task InlineSessions_EvictTheOldestFinishedRun_AndNeverARunningOne()
    {
        await using var runner = await FakeRunner.StartAsync();
        var launcher = new ToolLauncherService(runner.Client);
        var running = launcher.StartInlineRun(MakeTool("running"), "").Session!;

        for (int i = 0; i <= 16; i++)
        {
            await runner.SendExitAsync(launcher.StartInlineRun(MakeTool($"tool{i}"), "").Session!);
        }

        Assert.Null(launcher.GetInlineRunSession("tool0"));
        Assert.All(
            Enumerable.Range(1, 16),
            i => Assert.NotNull(launcher.GetInlineRunSession($"tool{i}")));
        Assert.Same(running, launcher.GetInlineRunSession("running"));
    }

    [Fact]
    public async Task InlineSessions_EvictTheRunThatFinishedFirst_EvenAfterTheClockWasSetBack()
    {
        await using var runner = await FakeRunner.StartAsync();
        var launcher = new ToolLauncherService(runner.Client);
        var finishedAt = typeof(InlineRunSession).GetField("_finishedAt", BindingFlags.Instance | BindingFlags.NonPublic)!;

        for (int i = 0; i <= 16; i++)
        {
            var session = launcher.StartInlineRun(MakeTool($"tool{i}"), "").Session!;
            await runner.SendExitAsync(session);
            finishedAt.SetValue(session, DateTimeOffset.Now.AddHours(-i));
        }

        Assert.Null(launcher.GetInlineRunSession("tool0"));
        Assert.All(Enumerable.Range(1, 16), i => Assert.NotNull(launcher.GetInlineRunSession($"tool{i}")));
    }

    [Fact]
    public async Task InlineSession_KeepsOutputAndReportsUnknownOutcome_WhenTheConnectionDrops()
    {
        await using var runner = await FakeRunner.StartAsync(OnlyTheFirstConnectionWorks);
        var launcher = new ToolLauncherService(runner.Client);
        var session = launcher.StartInlineRun(MakeTool(), "").Session!;
        await runner.SendOutputAsync(session, 1, "before the drop");
        await runner.FlushAsync();

        (await runner.Connection).Disconnect();
        var result = await session.Completion.WaitAsync(Patience);

        Assert.Equal(InlineRunState.OutcomeUnknown, result.FinalState);
        Assert.Equal("disconnected", result.ErrorCode);
        Assert.False(result.Cancelled);
        Assert.Null(session.ExitCode);
        Assert.Null(session.Duration);
        Assert.Equal("before the drop", session.Output);
    }

    private const string DefaultPipe = @"\\.\pipe\SysHub.v1.S-1-5-21-1-2-3-1001.s1.medium";
    private const string InstalledRunner = @"C:\Program Files\SysHub\SysHub.exe";

    /// <summary>Stands in for Windows, so no test can show a consent prompt.</summary>
    private sealed class FakeWindows
    {
        public List<ProcessStartInfo> Started { get; } = new();
        public Action OnStart { get; set; } = () => { };
        public int TimesClosed;
        public TaskCompletionSource Closed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ElevatedRestartHost Host(string? pipeName = DefaultPipe) => new(
            pipeName,
            startInfo =>
            {
                OnStart();
                Started.Add(startInfo);
            })
        {
            CloseThisCopy = () =>
            {
                Interlocked.Increment(ref TimesClosed);
                Closed.TrySetResult();
            }
        };
    }

    /// <summary>Makes the launcher first, as the app does, because it learns from the hello whether a restart is allowed.</summary>
    private static async Task<ToolLauncherService> ConnectWithLauncherAsync(FakeRunner runner, ElevatedRestartHost host)
    {
        var launcher = new ToolLauncherService(runner.Client, restartHost: host);
        await runner.ConnectAsync();
        return launcher;
    }

    private static RunnerElevationDto Verdict(string state, string? path = null, string? reason = null)
        => new() { State = state, Path = path, Reason = reason };

    private static object RestartHello(string checkedPath = InstalledRunner, uint? runnerPid = null)
        => RestartHello(Verdict(RunnerElevationDto.AllowedState, checkedPath), runnerPid);

    private static object RestartHello(RunnerElevationDto restart, uint? runnerPid = null)
        => MockRunnerPipeServer.DefaultHelloPayload(
            runnerPid: runnerPid,
            catalog: new RunnerDiscoverySnapshot { RestartAsAdministrator = restart });

    [Theory]
    [InlineData(DefaultPipe, InstalledRunner, new string[0])]
    [InlineData(DefaultPipe, @"C:\Program Files\Sysinternals\SysHub\SysHub.exe", new string[0])]
    [InlineData(DefaultPipe + ".ux-1c_A9", InstalledRunner, new[] { "--instance", "ux-1c_A9" })]
    public async Task ElevatedRestart_StartsTheRunningRunnerWithRunas_ThenQuits(string pipeName, string runnerPath, string[] expectedArguments)
    {
        const uint runnerPid = 4242;
        await using var runner = FakeRunner.Create(RestartHello(runnerPath, runnerPid));
        var windows = new FakeWindows();
        int quitsBeforeStart = -1;
        windows.OnStart = () => quitsBeforeStart = runner.Count("app.quit");
        var launcher = await ConnectWithLauncherAsync(runner, windows.Host(pipeName));

        Assert.Null(launcher.GetElevatedRestartBlocker());
        Assert.Empty(windows.Started);

        var result = await launcher.RestartAsAdministratorAsync();

        Assert.Equal(ElevatedRestartOutcome.Started, result.Outcome);
        var started = Assert.Single(windows.Started);
        Assert.Equal(runnerPath, started.FileName);
        Assert.Equal("runas", started.Verb);
        Assert.True(started.UseShellExecute);
        Assert.Equal(Path.GetDirectoryName(runnerPath), started.WorkingDirectory);
        Assert.Equal(expectedArguments, started.ArgumentList);
        Assert.Empty(started.Arguments);
        Assert.Equal(0, quitsBeforeStart);
        Assert.Equal(1, runner.Count("app.quit"));
    }

    [Theory]
    [InlineData(1223, ElevatedRestartOutcome.Declined)]
    [InlineData(2, ElevatedRestartOutcome.Failed)]
    public async Task ElevatedRestart_LeavesTheAppRunning_WhenTheElevatedCopyDoesNotStart(int win32Error, ElevatedRestartOutcome expected)
    {
        await using var runner = FakeRunner.Create(RestartHello());
        var windows = new FakeWindows { OnStart = () => throw new Win32Exception(win32Error) };

        var launcher = await ConnectWithLauncherAsync(runner, windows.Host());

        var result = await launcher.RestartAsAdministratorAsync();

        Assert.Equal(expected, result.Outcome);
        await runner.FlushAsync();
        Assert.Equal(0, runner.Count("app.quit"));
        Assert.Equal(0, windows.TimesClosed);
        Assert.Equal(RunnerConnectionState.Connected, runner.Client.ConnectionState);
        Assert.Null(launcher.GetElevatedRestartBlocker());
        Assert.True((await launcher.StartAcquireAsync(AcquireEdition.Store, upgrade: false)).Success);
        Assert.True(launcher.StartInlineRun(MakeTool(), "").Started);
    }

    [Theory]
    [InlineData(DefaultPipe, RunnerElevationDto.RefusedState, null, ElevatedRestartOutcome.Untrusted)]
    [InlineData(DefaultPipe, RunnerElevationDto.UncheckedState, null, ElevatedRestartOutcome.StillChecking)]
    [InlineData(DefaultPipe, RunnerElevationDto.AllowedState, null, ElevatedRestartOutcome.StillChecking)]
    [InlineData(DefaultPipe, "a state from a newer runner", InstalledRunner, ElevatedRestartOutcome.StillChecking)]
    [InlineData(DefaultPipe + ".two words", RunnerElevationDto.AllowedState, InstalledRunner, ElevatedRestartOutcome.UnknownInstance)]
    [InlineData(DefaultPipe + ".x\" --no-ui", RunnerElevationDto.AllowedState, InstalledRunner, ElevatedRestartOutcome.UnknownInstance)]
    [InlineData("some-other-pipe", RunnerElevationDto.AllowedState, InstalledRunner, ElevatedRestartOutcome.UnknownInstance)]
    [InlineData(null, RunnerElevationDto.AllowedState, InstalledRunner, ElevatedRestartOutcome.UnknownInstance)]
    public async Task ElevatedRestart_StartsNothing_WhenItCannotBeDoneSafely(
        string? pipeName, string state, string? checkedPath, ElevatedRestartOutcome expected)
    {
        const string reason = "SysHub can't restart itself as administrator, because a reason.";
        await using var runner = FakeRunner.Create(RestartHello(Verdict(state, checkedPath, reason)));
        var windows = new FakeWindows();
        var launcher = await ConnectWithLauncherAsync(runner, windows.Host(pipeName));

        var result = await launcher.RestartAsAdministratorAsync();

        Assert.Equal(expected, result.Outcome);
        Assert.NotEmpty(result.Message);
        if (expected == ElevatedRestartOutcome.Untrusted) Assert.Equal(reason, result.Message);
        Assert.Equal(result, launcher.GetElevatedRestartBlocker());
        Assert.Empty(windows.Started);
        await runner.FlushAsync();
        Assert.Equal(0, runner.Count("app.quit"));
    }

    [Fact]
    public async Task ElevatedRestart_FollowsTheNewestVerdictOfTheRunner()
    {
        await using var runner = FakeRunner.Create(RestartHello());
        var windows = new FakeWindows();
        var launcher = await ConnectWithLauncherAsync(runner, windows.Host());
        Assert.Null(launcher.GetElevatedRestartBlocker());

        const string reason = "SysHub can't restart itself as administrator, because a reason.";
        var refused = new RunnerDiscoverySnapshot { RestartAsAdministrator = Verdict(RunnerElevationDto.RefusedState, reason: reason) };
        await (await runner.Connection).SendEventAsync("catalog.changed", refused);
        await runner.FlushAsync();

        Assert.Equal(new ElevatedRestartResult(ElevatedRestartOutcome.Untrusted, reason), launcher.GetElevatedRestartBlocker());
        Assert.Equal(ElevatedRestartOutcome.Untrusted, (await launcher.RestartAsAdministratorAsync()).Outcome);
        Assert.Empty(windows.Started);
    }

    [Fact]
    public async Task ElevatedRestart_StartsNothing_WhenTheRunnerIsNotConnected()
    {
        await using var runner = FakeRunner.Create(RestartHello());
        var windows = new FakeWindows();
        var launcher = await ConnectWithLauncherAsync(runner, windows.Host());
        runner.Client.Close();

        Assert.Equal(ElevatedRestartOutcome.Failed, (await launcher.RestartAsAdministratorAsync()).Outcome);
        Assert.Empty(windows.Started);
    }

    [Fact]
    public async Task ElevatedRestart_StartsNothing_WhenAlreadyElevated()
    {
        await using var runner = FakeRunner.Create(MockRunnerPipeServer.DefaultHelloPayload(isElevated: true));
        var windows = new FakeWindows();

        var result = await (await ConnectWithLauncherAsync(runner, windows.Host())).RestartAsAdministratorAsync();

        Assert.Equal(ElevatedRestartOutcome.AlreadyElevated, result.Outcome);
        Assert.Empty(windows.Started);
    }

    [Fact]
    public async Task ElevatedRestart_WaitsForWorkInProgress()
    {
        await using var runner = FakeRunner.Create(RestartHello());
        var windows = new FakeWindows();
        var launcher = await ConnectWithLauncherAsync(runner, windows.Host());
        var session = launcher.StartInlineRun(MakeTool("procdump"), "").Session!;

        Assert.Equal(ElevatedRestartOutcome.WorkInProgress, (await launcher.RestartAsAdministratorAsync()).Outcome);
        Assert.Empty(windows.Started);
        Assert.False(session.IsFinished);

        await runner.SendExitAsync(session);
        await launcher.StartAcquireAsync(AcquireEdition.Store, upgrade: false);
        Assert.Equal(ElevatedRestartOutcome.WorkInProgress, (await launcher.RestartAsAdministratorAsync()).Outcome);
        Assert.Empty(windows.Started);
    }

    [Fact]
    public async Task ElevatedRestart_RefusesNewRunsInstallsAndASecondRestart_WhileThePromptIsOpen()
    {
        await using var runner = FakeRunner.Create(RestartHello());
        var prompt = new Gate();
        var windows = new FakeWindows { OnStart = prompt.Pass };
        var launcher = await ConnectWithLauncherAsync(runner, windows.Host());
        var restart = launcher.RestartAsAdministratorAsync();
        await prompt.Reached;

        var run = launcher.StartInlineRun(MakeTool("procdump"), "-ma 1234");
        Assert.False(run.Started);
        Assert.Null(run.Session);
        Assert.NotEmpty(run.RefusalMessage!);
        var install = await launcher.StartAcquireAsync(AcquireEdition.Store, upgrade: false, "Installing");
        Assert.Equal("restart_pending", install.ErrorCode);
        Assert.NotEmpty(install.Message);
        Assert.Equal(AcquireFlowState.Idle, launcher.AcquireState);
        Assert.False(launcher.HasAcquireLog);
        var second = await launcher.RestartAsAdministratorAsync();
        Assert.Equal(ElevatedRestartOutcome.RestartPending, second.Outcome);
        Assert.Equal(second, launcher.GetElevatedRestartBlocker());

        prompt.Open();
        Assert.Equal(ElevatedRestartOutcome.Started, (await restart).Outcome);
        Assert.Single(windows.Started);
        Assert.Equal(new[] { "app.quit" }, runner.Requests.Select(request => request.Type));

        var lateRun = launcher.StartInlineRun(MakeTool("procdump"), "");
        var lateInstall = await launcher.StartAcquireAsync(AcquireEdition.Store, upgrade: false);
        var lateRestart = await launcher.RestartAsAdministratorAsync();
        Assert.False(lateRun.Started);
        Assert.False(lateInstall.Success);
        Assert.Equal(ElevatedRestartOutcome.RestartPending, lateRestart.Outcome);
        Assert.All(new[] { run.RefusalMessage, install.Message, second.Message }, message => Assert.Contains("prompt", message));
        Assert.All(new[] { lateRun.RefusalMessage, lateInstall.Message, lateRestart.Message }, message =>
        {
            Assert.DoesNotContain("prompt", message);
            Assert.Contains("window is closing", message);
        });
        Assert.Single(windows.Started);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ElevatedRestart_ClosesThisCopy_WhenThePipeDropsWhileThePromptIsOpen(bool comesBack)
    {
        var mayReconnect = new TaskCompletionSource();
        await using var runner = FakeRunner.Create(connection =>
        {
            if (connection > 1) mayReconnect.Task.Wait(Patience);
            return RestartHello();
        });
        var prompt = new Gate();
        var windows = new FakeWindows { OnStart = prompt.Pass };
        var launcher = new ToolLauncherService(runner.Client, restartHost: windows.Host())
        {
            ReconnectPatience = comesBack ? Patience : TimeSpan.FromMilliseconds(50)
        };
        await runner.ConnectAsync();
        var dropped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runner.Client.Disconnected += () => dropped.TrySetResult();
        var restart = launcher.RestartAsAdministratorAsync();
        await prompt.Reached;

        (await runner.Connection).Disconnect();
        await dropped.Task.WaitAsync(Patience);
        prompt.Open();
        Assert.Equal(ElevatedRestartOutcome.Started, (await restart.WaitAsync(Patience)).Outcome);
        if (comesBack)
        {
            Assert.Equal(0, windows.TimesClosed);
            mayReconnect.SetResult();
        }

        await windows.Closed.Task.WaitAsync(Patience);
        Assert.Equal(1, windows.TimesClosed);
        Assert.Equal(comesBack ? 1 : 0, runner.Count("app.quit"));
        mayReconnect.TrySetResult();
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    public async Task ElevatedRestart_ClosesThisCopyItself_OnlyWhenTheRunnerDoesNot(bool runnerQuits, int expectedCloses)
    {
        RunnerClient? client = null;
        await using var runner = FakeRunner.Create(RestartHello(), handlers: new()
        {
            ["app.quit"] = async (conn, request, ct) =>
            {
                // Raised and not sent. Another app.quitting frame in this process makes IntentionalCloseAndAppQuitting lose
                // the race between its own frame and the handshake.
                var quitting = typeof(RunnerClient).GetField(nameof(RunnerClient.AppQuitting), BindingFlags.Instance | BindingFlags.NonPublic)!;
                if (runnerQuits) ((Action<RunnerAppQuittingEvent>)quitting.GetValue(client)!)(new RunnerAppQuittingEvent());
                await conn.SendOkAsync(request.Id, ct: ct);
            }
        });
        client = runner.Client;
        var windows = new FakeWindows();

        await (await ConnectWithLauncherAsync(runner, windows.Host())).RestartAsAdministratorAsync();

        Assert.Equal(1, runner.Count("app.quit"));
        Assert.Equal(expectedCloses, windows.TimesClosed);
    }

    [Fact]
    public async Task ElevatedRestart_LeavesTheUiThreadFree_WhileThePromptIsOpen()
    {
        await using var runner = FakeRunner.Create(RestartHello());
        var ui = new FakeUiThread();
        var prompt = new Gate();
        var windows = new FakeWindows { OnStart = prompt.Pass };
        var launcher = await ConnectWithLauncherAsync(runner, windows.Host());

        var restart = await ui.InvokeAsync(launcher.RestartAsAdministratorAsync);
        await prompt.Reached;
        Assert.True(await ui.InvokeAsync(() => ui.IsCurrent));

        prompt.Open();
        Assert.Equal(ElevatedRestartOutcome.Started, (await restart.WaitAsync(Patience)).Outcome);
    }

    private static RunnerAcquireExitEvent CancelledExit => new() { ExitCode = -1, Cancelled = true, Message = "Installation cancelled." };

    [Fact]
    public async Task Acquire_ShowsCancellingUntilTheOperationEnds_ThenLetsTheLogBeDismissed()
    {
        await using var runner = await FakeRunner.StartAsync();
        var launcher = new ToolLauncherService(runner.Client);
        var states = new List<AcquireFlowState>();
        var activeChanges = new List<bool>();
        launcher.AcquireFlowStateChanged += states.Add;
        launcher.AcquireStateChanged += activeChanges.Add;

        Assert.Equal(AcquireFlowState.Idle, launcher.AcquireState);
        Assert.False(launcher.DismissAcquireLog());
        Assert.True((await launcher.StartAcquireAsync(AcquireEdition.Store, upgrade: false, "Starting")).Success);
        Assert.False(launcher.DismissAcquireLog());

        Assert.True((await launcher.CancelAcquireAsync()).Success);
        Assert.Equal(AcquireFlowState.Cancelling, launcher.AcquireState);
        Assert.True(launcher.IsAcquireActive);
        Assert.False(launcher.DismissAcquireLog());
        await launcher.CancelAcquireAsync();
        await runner.FlushAsync();
        Assert.Equal(1, runner.Count("acquire.cancel"));

        await (await runner.Connection).SendEventAsync("acquire.exit", CancelledExit);
        await runner.FlushAsync();
        Assert.Equal(AcquireFlowState.Ended, launcher.AcquireState);
        Assert.Contains("Starting", launcher.AcquireLogText);
        Assert.Contains("Installation cancelled.", launcher.AcquireLogText);
        Assert.False((await launcher.CancelAcquireAsync()).Success);

        Assert.True(launcher.DismissAcquireLog());
        Assert.False(launcher.HasAcquireLog);
        Assert.Equal(
            new[] { AcquireFlowState.Running, AcquireFlowState.Cancelling, AcquireFlowState.Ended, AcquireFlowState.Idle },
            states);
        Assert.Equal(new[] { true, false }, activeChanges);
    }

    [Fact]
    public async Task Acquire_GoesBackToRunning_WhenTheCancelRequestFails()
    {
        await using var runner = await FakeRunner.StartAsync(handlers: new()
        {
            ["acquire.cancel"] = (conn, request, ct) => conn.SendErrorAsync(request.Id, "internal", "no", ct)
        });
        var launcher = new ToolLauncherService(runner.Client);
        await launcher.StartAcquireAsync(AcquireEdition.Auto, upgrade: false);

        var result = await launcher.CancelAcquireAsync();

        Assert.False(result.Success);
        Assert.Contains("still running", result.Message);
        Assert.Equal(AcquireFlowState.Running, launcher.AcquireState);
    }

    [Fact]
    public async Task Acquire_StaysEnded_WhenItEndsBeforeTheCancelRequestFails()
    {
        await using var runner = await FakeRunner.StartAsync(handlers: new()
        {
            ["acquire.cancel"] = async (conn, request, ct) =>
            {
                await conn.SendEventAsync("acquire.exit", new RunnerAcquireExitEvent { ExitCode = 0, Installed = true }, ct);
                await conn.SendErrorAsync(request.Id, "internal", "no", ct);
            }
        });
        var launcher = new ToolLauncherService(runner.Client);
        await launcher.StartAcquireAsync(AcquireEdition.Auto, upgrade: false);

        var result = await launcher.CancelAcquireAsync();

        Assert.False(result.Success);
        Assert.DoesNotContain("still running", result.Message);
        Assert.Contains("ended", result.Message);
        Assert.Equal(AcquireFlowState.Ended, launcher.AcquireState);
    }

    [Fact]
    public async Task Acquire_KeepsRunning_WhenTheRunnerIsSlowToConfirmTheStart()
    {
        await using var runner = await FakeRunner.StartAsync(handlers: new()
        {
            ["acquire.start"] = (conn, request, ct) => conn.SendErrorAsync(request.Id, "timeout", "Request 'acquire.start' timed out after 10s.", ct)
        });
        var launcher = new ToolLauncherService(runner.Client, restartHost: new FakeWindows().Host());

        var start = await launcher.StartAcquireAsync(AcquireEdition.Store, upgrade: false);

        Assert.False(start.Success);
        Assert.Equal(AcquireFlowState.Running, launcher.AcquireState);
        Assert.Contains(start.Message, launcher.AcquireLogText);
        Assert.Equal(ElevatedRestartOutcome.WorkInProgress, launcher.GetElevatedRestartBlocker()!.Outcome);

        Assert.True((await launcher.CancelAcquireAsync()).Success);
        await runner.FlushAsync();
        Assert.Equal(1, runner.Count("acquire.cancel"));
        await (await runner.Connection).SendEventAsync("acquire.exit", CancelledExit);
        await runner.FlushAsync();
        Assert.Equal(AcquireFlowState.Ended, launcher.AcquireState);
    }

    [Fact]
    public async Task Acquire_Ends_WhenTheRunnerHasNothingToCancel()
    {
        await using var runner = await FakeRunner.StartAsync(handlers: new()
        {
            ["acquire.cancel"] = (conn, request, ct) => conn.SendOkAsync(request.Id, new { cancelled = false }, ct)
        });
        var launcher = new ToolLauncherService(runner.Client);
        await launcher.StartAcquireAsync(AcquireEdition.Store, upgrade: false, "Starting");

        var cancel = await launcher.CancelAcquireAsync();

        Assert.False(cancel.Success);
        Assert.Equal("not_running", cancel.ErrorCode);
        Assert.Equal(AcquireFlowState.Ended, launcher.AcquireState);
        Assert.Equal(AcquireOutcome.Unknown, launcher.LastAcquireResult!.Outcome);

        var announced = new List<AcquireResult?>();
        launcher.AcquireFlowStateChanged += _ => announced.Add(launcher.LastAcquireResult);
        await (await runner.Connection).SendEventAsync(
            "acquire.exit", new RunnerAcquireExitEvent { ExitCode = 0, Installed = true, Message = "Done." });
        await runner.FlushAsync();
        Assert.Equal(new[] { new AcquireResult(AcquireOutcome.Succeeded, "Done.", true) }, announced);
        Assert.True(launcher.DismissAcquireLog());
    }

    [Fact]
    public async Task Acquire_KeepsItsResult_WhenItEndsJustBeforeTheRunnerAnswersACancel()
    {
        await using var runner = await FakeRunner.StartAsync(handlers: new()
        {
            ["acquire.cancel"] = async (conn, request, ct) =>
            {
                await conn.SendEventAsync("acquire.exit", new RunnerAcquireExitEvent { Installed = true, Message = "Done." }, ct);
                await conn.SendOkAsync(request.Id, new { cancelled = false }, ct);
            }
        });
        var launcher = new ToolLauncherService(runner.Client);
        await launcher.StartAcquireAsync(AcquireEdition.Store, upgrade: false);

        Assert.False((await launcher.CancelAcquireAsync()).Success);

        Assert.Equal(AcquireFlowState.Ended, launcher.AcquireState);
        Assert.Equal(new AcquireResult(AcquireOutcome.Succeeded, "Done.", true), launcher.LastAcquireResult);
    }

    [Fact]
    public async Task Acquire_IsNotEndedByTheExitOfTheOperationBeforeIt()
    {
        await using var runner = await FakeRunner.StartAsync(handlers: new()
        {
            ["acquire.cancel"] = (conn, request, ct) => conn.SendOkAsync(request.Id, new { cancelled = false }, ct)
        });
        var launcher = new ToolLauncherService(runner.Client);
        await launcher.StartAcquireAsync(AcquireEdition.Store, upgrade: false);
        await Task.WhenAny(launcher.CancelAcquireAsync(), Task.Delay(300));
        await launcher.StartAcquireAsync(AcquireEdition.Store, upgrade: true);
        bool secondIsInstalling = runner.Count("acquire.start") == 2;

        await (await runner.Connection).SendEventAsync("acquire.exit", new RunnerAcquireExitEvent { Installed = true, Message = "The first one." });
        await runner.FlushAsync();

        Assert.Equal(secondIsInstalling, launcher.IsAcquireActive);
    }

    [Theory]
    [InlineData(0, false, false, true, AcquireOutcome.Succeeded)]
    [InlineData(-1, true, false, false, AcquireOutcome.Cancelled)]
    [InlineData(-2, false, true, false, AcquireOutcome.TimedOut)]
    [InlineData(1, false, false, false, AcquireOutcome.Failed)]
    [InlineData(5, false, false, true, AcquireOutcome.Failed)]
    public async Task Acquire_RemembersHowItEnded_UntilTheNextOneStarts(
        int exitCode, bool cancelled, bool timedOut, bool installed, AcquireOutcome expected)
    {
        await using var runner = await FakeRunner.StartAsync();
        var launcher = new ToolLauncherService(runner.Client);
        await launcher.StartAcquireAsync(AcquireEdition.Store, upgrade: false);
        Assert.Null(launcher.LastAcquireResult);
        var announced = new List<AcquireResult?>();
        launcher.AcquireFlowStateChanged += _ => announced.Add(launcher.LastAcquireResult);

        await (await runner.Connection).SendEventAsync("acquire.exit", new RunnerAcquireExitEvent
        {
            ExitCode = exitCode,
            Cancelled = cancelled,
            TimedOut = timedOut,
            Installed = installed,
            Message = "What the runner said."
        });
        await runner.FlushAsync();

        var result = new AcquireResult(expected, "What the runner said.", installed);
        Assert.Equal(new[] { result }, announced);
        Assert.True(launcher.DismissAcquireLog());
        Assert.Equal(result, launcher.LastAcquireResult);

        await launcher.StartAcquireAsync(AcquireEdition.Store, upgrade: true);
        Assert.Null(launcher.LastAcquireResult);
    }

    [Theory]
    [InlineData(true, AcquireFlowState.Running, null)]
    [InlineData(false, AcquireFlowState.Ended, AcquireOutcome.Unknown)]
    public async Task Acquire_LetsTheReconnectDecide_WhenTheConnectionDropsDuringTheStart(
        bool runnerIsInstalling, AcquireFlowState expected, AcquireOutcome? outcome)
    {
        await using var runner = await FakeRunner.StartAsync(
            connection => MockRunnerPipeServer.DefaultHelloPayload(acquireActive: connection > 1 && runnerIsInstalling),
            new()
            {
                ["acquire.start"] = (conn, _, _) =>
                {
                    conn.Disconnect();
                    return Task.CompletedTask;
                }
            });
        var launcher = new ToolLauncherService(runner.Client);
        var reconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runner.Client.ReconnectCompleted += _ => reconnected.TrySetResult();

        var start = await launcher.StartAcquireAsync(AcquireEdition.Store, upgrade: false);
        Assert.False(start.Success);
        await reconnected.Task.WaitAsync(Patience);

        Assert.Equal(expected, launcher.AcquireState);
        Assert.Equal(outcome, launcher.LastAcquireResult?.Outcome);
    }

    [Theory]
    [InlineData(true, AcquireFlowState.Running)]
    [InlineData(false, AcquireFlowState.Ended)]
    public async Task Acquire_KeepsWhatTheReconnectFound_WhenTheAnswerToTheStartComesLate(bool runnerIsInstalling, AcquireFlowState expected)
    {
        await using var runner = await FakeRunner.StartAsync(
            connection => MockRunnerPipeServer.DefaultHelloPayload(acquireActive: connection > 1 && runnerIsInstalling),
            new() { ["acquire.start"] = (conn, _, _) => { conn.Disconnect(); return Task.CompletedTask; } });
        var launcher = new ToolLauncherService(runner.Client);
        var reconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runner.Client.ReconnectCompleted += _ => reconnected.TrySetResult();
        var slowHop = new HeldContext();
        Task<LaunchResult> start;
        SynchronizationContext.SetSynchronizationContext(slowHop);
        try { start = launcher.StartAcquireAsync(AcquireEdition.Store, upgrade: false); }
        finally { SynchronizationContext.SetSynchronizationContext(null); }

        await reconnected.Task.WaitAsync(Patience);
        var found = (launcher.AcquireState, launcher.LastAcquireResult, launcher.AcquireLogText);
        slowHop.Release.SetResult();

        Assert.Equal(runnerIsInstalling, (await start.WaitAsync(Patience)).Success);
        Assert.Equal(expected, launcher.AcquireState);
        Assert.Equal(found, (launcher.AcquireState, launcher.LastAcquireResult, launcher.AcquireLogText));
    }

    [Fact]
    public async Task Acquire_IsEndedOnlyByAHello_OfALaterConnectionThanItsOwn()
    {
        await using var runner = await FakeRunner.StartAsync();
        var launcher = new ToolLauncherService(runner.Client);
        long ownConnection = runner.Client.ConnectionEpoch;
        await launcher.StartAcquireAsync(AcquireEdition.Store, upgrade: false);

        // The app queues the hello of a new connection for the UI thread, so an install can start there before it is handled.
        var hello = typeof(RunnerClient).GetField(nameof(RunnerClient.SnapshotRehydratedWithEpoch), BindingFlags.Instance | BindingFlags.NonPublic)!;
        var handle = (Action<RunnerHelloReply, long>)hello.GetValue(runner.Client)!;
        handle(new RunnerHelloReply { AcquireActive = false }, ownConnection);
        Assert.Equal(AcquireFlowState.Running, launcher.AcquireState);

        handle(new RunnerHelloReply { AcquireActive = false }, ownConnection + 1);
        Assert.Equal(AcquireFlowState.Ended, launcher.AcquireState);
        Assert.Equal(AcquireOutcome.Unknown, launcher.LastAcquireResult?.Outcome);
    }

    [Fact]
    public async Task APermanentLoss_EndsTheInstallAndTheRuns_WithAnUnknownResult()
    {
        await using var runner = await FakeRunner.StartAsync(connection => MockRunnerPipeServer.DefaultHelloPayload(
            protocolVersion: connection == 1 ? RunnerProtocol.ProtocolVersion : RunnerProtocol.ProtocolVersion + 1));
        var launcher = new ToolLauncherService(runner.Client);
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runner.Client.ConnectionLostPermanently += () => lost.TrySetResult();
        await launcher.StartAcquireAsync(AcquireEdition.Store, upgrade: false);
        var run = launcher.StartInlineRun(MakeTool(), "").Session!;

        await runner.DropConnectionAsync();
        await lost.Task.WaitAsync(Patience);

        Assert.Equal(InlineRunState.OutcomeUnknown, run.State);
        Assert.Equal(AcquireFlowState.Ended, launcher.AcquireState);
        Assert.Equal(AcquireOutcome.Unknown, launcher.LastAcquireResult?.Outcome);
    }

    [Fact]
    public async Task Acquire_EndsWithoutAResult_WhenItEndedDuringADisconnect()
    {
        await using var runner = await FakeRunner.StartAsync(
            connection => MockRunnerPipeServer.DefaultHelloPayload(acquireActive: connection == 1));
        var launcher = new ToolLauncherService(runner.Client, initialAcquireActive: true);
        var reconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runner.Client.ReconnectCompleted += _ => reconnected.TrySetResult();

        (await runner.Connection).Disconnect();
        await reconnected.Task.WaitAsync(Patience);

        Assert.Equal(AcquireFlowState.Ended, launcher.AcquireState);
        Assert.Equal(AcquireOutcome.Unknown, launcher.LastAcquireResult!.Outcome);
        Assert.NotEmpty(launcher.LastAcquireResult.Message);
        Assert.Null(launcher.LastAcquireResult.IsEditionInstalled);
    }

    [Theory]
    [InlineData("acquire_failed", AcquireFlowState.Ended)]
    [InlineData("busy", AcquireFlowState.Running)]
    public async Task Acquire_EndsOnARefusedStart_UnlessTheRunnerIsAlreadyBusyWithOne(string code, AcquireFlowState expected)
    {
        await using var runner = await FakeRunner.StartAsync(handlers: new()
        {
            ["acquire.start"] = (conn, request, ct) => conn.SendErrorAsync(request.Id, code, "the reason", ct)
        });
        var launcher = new ToolLauncherService(runner.Client);

        var start = await launcher.StartAcquireAsync(AcquireEdition.Store, upgrade: false);

        Assert.False(start.Success);
        Assert.Equal(code, start.ErrorCode);
        Assert.Equal(expected, launcher.AcquireState);
        Assert.Equal(expected == AcquireFlowState.Ended ? new AcquireResult(AcquireOutcome.Failed, "the reason") : null, launcher.LastAcquireResult);
        Assert.Contains("the reason", launcher.AcquireLogText);
        Assert.Equal(expected == AcquireFlowState.Ended, launcher.DismissAcquireLog());
    }

    [Fact]
    public async Task Acquire_ResultIsUnknown_WhenThePipeClosesDuringTheStart()
    {
        await using var runner = await FakeRunner.StartAsync(handlers: new()
        {
            ["acquire.start"] = (conn, request, ct) => conn.SendErrorAsync(request.Id, "io_error", "Cannot access a closed pipe.", ct)
        });
        var launcher = new ToolLauncherService(runner.Client);

        var start = await launcher.StartAcquireAsync(AcquireEdition.Store, upgrade: false);

        Assert.False(start.Success);
        Assert.Equal(AcquireOutcome.Unknown, launcher.LastAcquireResult?.Outcome);
        Assert.Contains("can't tell whether the installation or update started", start.Message);
        Assert.DoesNotContain("closed pipe", launcher.AcquireLogText);
    }

    [Fact]
    public async Task Acquire_ChangesNothing_WhenItIsStartedWhileReconnecting()
    {
        await using var runner = await FakeRunner.StartAsync(OnlyTheFirstConnectionWorks);
        var launcher = new ToolLauncherService(runner.Client);
        await launcher.StartAcquireAsync(AcquireEdition.Store, upgrade: false, "The last log");
        await (await runner.Connection).SendEventAsync("acquire.exit", new RunnerAcquireExitEvent { Installed = true, Message = "Done." });
        await runner.FlushAsync();
        string lastLog = launcher.AcquireLogText;
        await runner.DropConnectionAsync();

        var start = await launcher.StartAcquireAsync(AcquireEdition.Store, upgrade: true, "The next log");

        Assert.False(start.Success);
        Assert.Contains("nothing was started", start.Message);
        Assert.Equal(1, runner.Count("acquire.start"));
        Assert.Equal(AcquireFlowState.Ended, launcher.AcquireState);
        Assert.Equal(new AcquireResult(AcquireOutcome.Succeeded, "Done.", true), launcher.LastAcquireResult);
        Assert.Contains("The last log", lastLog);
        Assert.Equal(lastLog, launcher.AcquireLogText);
    }

    [Fact]
    public async Task Acquire_GoesBackToRunning_WhenTheCancelRequestThrows()
    {
        await using var runner = await FakeRunner.StartAsync(handlers: new()
        {
            ["acquire.cancel"] = (_, _, _) => Task.CompletedTask
        });
        var launcher = new ToolLauncherService(runner.Client);
        await launcher.StartAcquireAsync(AcquireEdition.Store, upgrade: false);

        var cancel = launcher.CancelAcquireAsync();
        await runner.FlushAsync();
        runner.Client.Close();

        Assert.False((await cancel.WaitAsync(Patience)).Success);
        Assert.Equal(AcquireFlowState.Running, launcher.AcquireState);
    }

    [Theory]
    [InlineData("acquire.start", new[] { AcquireFlowState.Running, AcquireFlowState.Ended })]
    [InlineData("acquire.cancel", new[] { AcquireFlowState.Running, AcquireFlowState.Cancelling, AcquireFlowState.Running })]
    public async Task Acquire_ReportsARefusedRequestOnTheUiThread(string refused, AcquireFlowState[] expected)
    {
        await using var runner = await FakeRunner.StartAsync(handlers: new()
        {
            [refused] = (conn, request, ct) => conn.SendErrorAsync(request.Id, "internal", "no", ct)
        });
        var launcher = new ToolLauncherService(runner.Client);
        var ui = new FakeUiThread();
        var raised = new ConcurrentQueue<(AcquireFlowState State, bool OnUi)>();
        launcher.AcquireFlowStateChanged += state => raised.Enqueue((state, ui.IsCurrent));

        var requests = await ui.InvokeAsync(async () =>
        {
            await launcher.StartAcquireAsync(AcquireEdition.Store, upgrade: false);
            await launcher.CancelAcquireAsync();
        });
        await requests.WaitAsync(Patience);

        Assert.Equal(expected.Select(state => (state, true)), raised);
    }

    [Fact]
    public async Task Acquire_StaysCancelling_WhenAReconnectFindsTheOperationStillRunning()
    {
        await using var runner = await FakeRunner.StartAsync(MockRunnerPipeServer.DefaultHelloPayload(acquireActive: true));
        var launcher = new ToolLauncherService(runner.Client, initialAcquireActive: true);
        var reconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runner.Client.ReconnectCompleted += _ => reconnected.TrySetResult();
        await launcher.CancelAcquireAsync();

        (await runner.Connection).Disconnect();
        await reconnected.Task.WaitAsync(Patience);

        Assert.Equal(AcquireFlowState.Cancelling, launcher.AcquireState);
    }

    [Theory]
    [InlineData(AcquireEdition.Auto, "auto")]
    [InlineData(AcquireEdition.Store, "store")]
    [InlineData(AcquireEdition.WinGetPortable, "portable")]
    public async Task Acquire_SendsTheEditionTheRunnerParses(AcquireEdition edition, string expected)
    {
        await using var runner = await FakeRunner.StartAsync();

        await new ToolLauncherService(runner.Client).StartAcquireAsync(edition, upgrade: true);

        var request = runner.Requests.Single(r => r.Type == "acquire.start").Data;
        Assert.Equal(expected, request.GetProperty("edition").GetString());
        Assert.True(request.GetProperty("upgrade").GetBoolean());
    }

    private static ToolsFolderReader DiskWith(params string[] files)
    {
        var folders = files.Select(file => Path.GetDirectoryName(file)!)
            .SelectMany(folder => new[] { folder, Path.GetDirectoryName(folder)! })
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return new ToolsFolderReader(
            path => folders.Contains(path) ? FileSystemEntryKind.Folder
                : files.Contains(path, StringComparer.OrdinalIgnoreCase) ? FileSystemEntryKind.File
                : FileSystemEntryKind.Missing,
            path => files
                .Where(file => string.Equals(Path.GetDirectoryName(file), path, StringComparison.OrdinalIgnoreCase))
                .Select(file => Path.GetFileName(file)));
    }

    [Theory]
    [InlineData(null, ToolsFolderVerdict.ClearsOverride)]
    [InlineData("   ", ToolsFolderVerdict.ClearsOverride)]
    [InlineData("\"D:\\Suite\"", ToolsFolderVerdict.Malformed)]
    [InlineData(@"D:\Su|te", ToolsFolderVerdict.Malformed)]
    [InlineData("D:\\Su\0ite", ToolsFolderVerdict.Malformed)]
    [InlineData(@"D:\Suite:stream", ToolsFolderVerdict.Malformed)]
    [InlineData("Suite", ToolsFolderVerdict.Relative)]
    [InlineData(@"\Suite", ToolsFolderVerdict.Relative)]
    [InlineData("D:Suite", ToolsFolderVerdict.Relative)]
    [InlineData(@"D:\Nowhere", ToolsFolderVerdict.Missing)]
    [InlineData(@"D:\Suite\pslist64.exe", ToolsFolderVerdict.NotAFolder)]
    [InlineData(@"D:\Documents", ToolsFolderVerdict.NoTools)]
    [InlineData(@"  D:\Suite  ", ToolsFolderVerdict.Valid)]
    [InlineData(@"D:\Package", ToolsFolderVerdict.Valid)]
    public void ToolsFolder_IsAcceptedOnlyWhenTheRunnerWouldFindTools(string? candidate, ToolsFolderVerdict expected)
    {
        var disk = DiskWith(
            @"D:\Suite\pslist64.exe",
            @"D:\Package\Tools\PROCEXP.EXE",
            @"D:\Documents\notepad.exe",
            @"D:\Documents\procexp.txt",
            @"D:\Documents\procexp64a.exe",
            @"D:\Documents\SysinternalsSuite.exe",
            @"D:\Documents\RunUnpackaged.exe",
            @"D:\Documents\64.exe");

        var check = ToolsFolderValidator.Check(candidate, disk);

        Assert.Equal(expected, check.Verdict);
        Assert.Equal((candidate ?? string.Empty).Trim(), check.Folder);
        Assert.Equal(expected is ToolsFolderVerdict.Valid or ToolsFolderVerdict.ClearsOverride, check.CanApply);
        Assert.Equal(check.CanApply, check.Message.Length == 0);
    }

    [Theory]
    [InlineData(typeof(UnauthorizedAccessException))]
    [InlineData(typeof(IOException))]
    public void ToolsFolder_ThatCannotBeListed_IsReportedAsUnreadable(Type failure)
    {
        var reader = new ToolsFolderReader(_ => FileSystemEntryKind.Folder, _ => throw (Exception)Activator.CreateInstance(failure)!);
        Assert.Equal(ToolsFolderVerdict.Unreadable, ToolsFolderValidator.Check(@"D:\Locked", reader).Verdict);
    }

    [Fact]
    public void ToolsFolder_OnAShareThatDoesNotAnswer_IsNotCalledMissing()
    {
        var share = ToolsFolderValidator.Check($@"\\localhost\syshub-{Guid.NewGuid():N}\tools", ToolsFolderReader.System);
        Assert.Equal(ToolsFolderVerdict.Unreachable, share.Verdict);
        Assert.Contains("can't reach", share.Message);
        Assert.False(share.CanApply);

        var missing = ToolsFolderValidator.Check(Path.Combine(Path.GetTempPath(), $"syshub-{Guid.NewGuid():N}"), ToolsFolderReader.System);
        Assert.Equal(ToolsFolderVerdict.Missing, missing.Verdict);
        Assert.Contains("can't find", missing.Message);
    }

    [Fact]
    public void ToolsFolder_OnDisk_IsJudgedByItsFiles()
    {
        string folder = Directory.CreateTempSubdirectory("syshub-tools-").FullName;
        try
        {
            ToolsFolderVerdict Judge(string path) => ToolsFolderValidator.Check(path, ToolsFolderReader.System).Verdict;
            Assert.Equal(ToolsFolderVerdict.NoTools, Judge(folder));
            string tool = Path.Combine(folder, "pslist.exe");
            File.WriteAllText(tool, string.Empty);
            Assert.Equal(ToolsFolderVerdict.Valid, Judge(folder));
            Assert.Equal(ToolsFolderVerdict.NotAFolder, Judge(tool));
            Assert.Equal(ToolsFolderVerdict.Missing, Judge(Path.Combine(folder, "gone")));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void ToolsFolder_WhoseOnlyToolIsALinkToNoFile_HasNoTools()
    {
        ToolsFolderReader ReaderWhere(FileSystemEntryKind linkLeadsTo) => new(
            path => path == @"D:\Links" ? FileSystemEntryKind.Folder
                : path == @"D:\Links\pslist.exe" ? linkLeadsTo
                : FileSystemEntryKind.Missing,
            _ => new[] { "pslist.exe" });

        Assert.Equal(ToolsFolderVerdict.NoTools, ToolsFolderValidator.Check(@"D:\Links", ReaderWhere(FileSystemEntryKind.Missing)).Verdict);
        Assert.Equal(ToolsFolderVerdict.NoTools, ToolsFolderValidator.Check(@"D:\Links", ReaderWhere(FileSystemEntryKind.Folder)).Verdict);
        Assert.Equal(ToolsFolderVerdict.Valid, ToolsFolderValidator.Check(@"D:\Links", ReaderWhere(FileSystemEntryKind.File)).Verdict);
    }

    /// <summary>A theory that is reported as skipped when this account may not create symbolic links.</summary>
    private sealed class SymbolicLinkTheoryAttribute : TheoryAttribute
    {
        public SymbolicLinkTheoryAttribute()
        {
            const int ERROR_PRIVILEGE_NOT_HELD = 1314;
            string link = Path.Combine(Path.GetTempPath(), $"syshub-link-{Guid.NewGuid():N}");
            try
            {
                File.CreateSymbolicLink(link, "nowhere");
                File.Delete(link);
            }
            catch (IOException ex) when ((ex.HResult & 0xFFFF) == ERROR_PRIVILEGE_NOT_HELD)
            {
                Skip = "This account may not create symbolic links. Turn on Developer Mode to run this test.";
            }
        }
    }

    [SymbolicLinkTheory]
    [InlineData("target.exe", FileSystemEntryKind.File)]
    [InlineData("gone.exe", FileSystemEntryKind.Missing)]
    [InlineData("folder", FileSystemEntryKind.Missing)]
    public void ToolsFolder_OnDisk_FollowsALinkToWhatItLeadsTo(string target, FileSystemEntryKind expected)
    {
        string root = Directory.CreateTempSubdirectory("syshub-links-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(root, "target.exe"), string.Empty);
            Directory.CreateDirectory(Path.Combine(root, "folder"));
            string link = Path.Combine(root, "pslist.exe");
            File.CreateSymbolicLink(link, Path.Combine(root, target));

            Assert.Equal(expected, ToolsFolderReader.System.GetKind(link));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData(@"\")]
    [InlineData("..")]
    [InlineData(" .")]
    [InlineData(@"\...")]
    public async Task ToolsFolder_Apply_SavesTheFullPath_HoweverItWasTyped(string typedAfterTheFolder)
    {
        string folder = Directory.CreateTempSubdirectory("syshub-tools-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(folder, "pslist.exe"), string.Empty);
            await using var runner = await StartSettingsRunnerAsync("");
            var settings = new SettingsService(runner.Client, runner.Hello.Settings);
            var discovery = new SysinternalsDiscoveryService(runner.Client, settings, runner.Hello.Catalog);

            var applied = await discovery.ApplyCustomToolsFolderAsync(folder + typedAfterTheFolder);

            Assert.Equal(ToolsFolderApplyStatus.Applied, applied.Status);
            Assert.Equal(folder, settings.Current.CustomToolsDirectory);
            Assert.Equal(folder, applied.Folder);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Theory]
    [InlineData(@"D:\Suite")]
    [InlineData("")]
    public async Task ToolsFolder_Apply_IsNotASuccess_WhenTheRescanFindsNoTools(string candidate)
    {
        await using var runner = await StartSettingsRunnerAsync(@"D:\Old", overrides: new()
        {
            ["tools.rescan"] = (conn, request, ct) => conn.SendOkAsync(request.Id, new RunnerDiscoverySnapshot(), ct)
        });

        var result = await MakeDiscovery(runner).Discovery.ApplyCustomToolsFolderAsync(candidate);

        Assert.Equal(ToolsFolderApplyStatus.AppliedWithoutTools, result.Status);
        Assert.True(result.IsApplied);
        Assert.True(result.CanRevert);
        Assert.Contains("no Sysinternals tools", result.Message);
    }

    [Fact]
    public void ToolsFolder_KnowsExactlyTheToolsInTheRunnerCatalog()
    {
        static string ThisFile([CallerFilePath] string path = "") => path;
        string catalog = Path.Combine(
            Path.GetDirectoryName(ThisFile())!, "..", "..", "native", "syshub-runner", "assets", "catalog.json");
        using var json = JsonDocument.Parse(File.ReadAllText(catalog));
        var ids = json.RootElement.GetProperty("entries").EnumerateArray().Select(entry => entry.GetProperty("id").GetString()!);

        Assert.Equal(ids.Order(StringComparer.Ordinal), ToolsFolderValidator.CatalogToolIds.Order(StringComparer.Ordinal));
    }

    private static RunnerDiscoverySnapshot SnapshotOf(params string[] installedPaths) => new()
    {
        InstallInfo = new RunnerInstallInfo { IsFound = installedPaths.Length > 0 },
        Tools = installedPaths.Select(path => new RunnerToolDto
        {
            Id = Path.GetFileNameWithoutExtension(path),
            DisplayName = Path.GetFileNameWithoutExtension(path),
            FullExecutablePath = path,
            IsInstalled = true
        }).ToList()
    };

    /// <summary>A runner that saves the custom folder and finds one tool after every rescan.</summary>
    /// <param name="held">A request type that gets no answer until the gate opens.</param>
    private static Task<FakeRunner> StartSettingsRunnerAsync(
        string savedFolder,
        bool isElevated = false,
        Dictionary<string, RequestHandler>? overrides = null,
        string? refusedFolder = null,
        (string Request, Gate Gate)? held = null)
    {
        var handlers = new Dictionary<string, RequestHandler>
        {
            ["settings.patch"] = async (conn, request, ct) =>
            {
                string folder = request.Data.GetProperty("customToolsDirectory").GetString()!;
                if (folder == refusedFolder)
                {
                    await conn.SendErrorAsync(request.Id, "settings_error", "disk full", ct);
                    return;
                }
                var saved = new HubSettings { CustomToolsDirectory = folder };
                await conn.SendEventAsync("settings.changed", saved, ct);
                await conn.SendOkAsync(request.Id, saved, ct);
            },
            ["tools.rescan"] = (conn, request, ct) => conn.SendOkAsync(request.Id, SnapshotOf(@"D:\Suite\pslist64.exe"), ct),
            ["pin.set"] = (conn, request, ct) => conn.SendOkAsync(request.Id, ct: ct)
        };
        foreach (var (type, handler) in overrides ?? new())
        {
            handlers[type] = handler;
        }
        if (held is { } hold)
        {
            var answer = handlers[hold.Request];
            handlers[hold.Request] = async (conn, request, ct) =>
            {
                await Task.Run(hold.Gate.Pass, ct);
                await answer(conn, request, ct);
            };
        }
        return FakeRunner.StartAsync(
            MockRunnerPipeServer.DefaultHelloPayload(
                isElevated: isElevated,
                settings: new HubSettings { CustomToolsDirectory = savedFolder }),
            handlers);
    }

    private static readonly ToolsFolderReader Disk =
        DiskWith(@"D:\Suite\pslist64.exe", @"D:\Old\procexp.exe", @"D:\Documents\notepad.exe");

    private static ToolsFolderReader DiskThatHolds(params (string Folder, Gate Gate)[] slowFolders) => Disk with
    {
        GetKind = path =>
        {
            foreach (var (folder, gate) in slowFolders)
            {
                if (path == folder) gate.Pass();
            }
            return Disk.GetKind(path);
        }
    };

    private static (SettingsService Settings, SysinternalsDiscoveryService Discovery) MakeDiscovery(
        FakeRunner runner,
        ToolsFolderReader? disk = null)
    {
        var settings = new SettingsService(runner.Client, runner.Hello.Settings);
        return (settings, new SysinternalsDiscoveryService(
            runner.Client, settings, runner.Hello.Catalog, folderReader: disk ?? Disk)
        {
            UsualSaveTime = TimeSpan.FromMilliseconds(20)
        });
    }

    private static Task StageReachedAsync(SysinternalsDiscoveryService discovery, ToolsFolderApplyStage stage)
    {
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        discovery.ToolsFolderApplyChanged += (_, _) =>
        {
            if (discovery.ToolsFolderApplyInProgress?.Stage == stage) reached.TrySetResult();
        };
        return reached.Task.WaitAsync(Patience);
    }

    [Fact]
    public async Task ToolsFolder_Apply_EndsAtOnceWhenCancelled_ThoughTheDiskIsStillBusy()
    {
        await using var runner = await StartSettingsRunnerAsync(@"D:\Old");
        var share = new Gate();
        var (settings, discovery) = MakeDiscovery(runner, DiskThatHolds((@"D:\Suite", share)));
        using var cancel = new CancellationTokenSource();
        var apply = discovery.ApplyCustomToolsFolderAsync(@"D:\Suite", cancel.Token);
        await share.Reached;

        cancel.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => apply.WaitAsync(TimeSpan.FromSeconds(1)));
        Assert.Null(discovery.ToolsFolderApplyInProgress);
        Assert.Null(discovery.LastToolsFolderApply);
        share.Open();
        await runner.FlushAsync();
        Assert.Equal(0, runner.Count("settings.patch"));
        Assert.Equal(@"D:\Old", settings.Current.CustomToolsDirectory);
    }

    [Fact]
    public async Task ToolsFolder_Apply_LosesToANewerOne_AndEndsAtOnce()
    {
        await using var runner = await StartSettingsRunnerAsync("");
        var (olderShare, newerShare) = (new Gate(), new Gate());
        var (settings, discovery) = MakeDiscovery(runner, DiskThatHolds((@"D:\Suite", olderShare), (@"D:\Old", newerShare)));
        var olderApply = discovery.ApplyCustomToolsFolderAsync(@"D:\Suite");
        await olderShare.Reached;

        var newerApply = discovery.ApplyCustomToolsFolderAsync(@"D:\Old");
        Assert.Equal(ToolsFolderApplyStatus.Superseded, (await olderApply.WaitAsync(TimeSpan.FromSeconds(1))).Status);
        Assert.Equal(new ToolsFolderApply(@"D:\Old", ToolsFolderApplyStage.CheckingFolder), discovery.ToolsFolderApplyInProgress);
        Assert.Null(discovery.LastToolsFolderApply);
        newerShare.Open();
        var newer = await newerApply.WaitAsync(Patience);
        olderShare.Open();
        await runner.FlushAsync();

        Assert.Equal(ToolsFolderApplyStatus.Applied, newer.Status);
        Assert.Equal(newer, discovery.LastToolsFolderApply);
        Assert.Equal(@"D:\Old", settings.Current.CustomToolsDirectory);
        Assert.Equal(1, runner.Count("settings.patch"));
    }

    private static Task AssertStaysInProgressAsync(Task work)
        => Assert.ThrowsAsync<TimeoutException>(() => work.WaitAsync(TimeSpan.FromMilliseconds(100)));

    [Theory]
    [InlineData("settings.patch", @"D:\Old", null, ToolsFolderApplyStatus.Applied, @"D:\Old")]
    [InlineData("settings.patch", @"D:\Nowhere", null, ToolsFolderApplyStatus.Rejected, @"D:\Suite")]
    [InlineData("settings.patch", @"D:\Old", @"D:\Old", ToolsFolderApplyStatus.SaveFailed, @"D:\Suite")]
    [InlineData("tools.rescan", @"D:\Nowhere", null, ToolsFolderApplyStatus.Rejected, @"D:\Suite")]
    public async Task ToolsFolder_Apply_WaitsForAnOlderSave_AndThenTellsTheTruthAboutBoth(
        string slowRequest, string newerFolder, string? refusedFolder, ToolsFolderApplyStatus expected, string expectedSetting)
    {
        var runnerIsFree = new Gate();
        await using var runner = await StartSettingsRunnerAsync("", refusedFolder: refusedFolder, held: (slowRequest, runnerIsFree));
        var ui = new FakeUiThread();
        var (settings, discovery) = MakeDiscovery(runner);
        var moments = new ConcurrentQueue<(ToolsFolderApply? InProgress, ToolsFolderApplyResult? Last)>();
        discovery.ToolsFolderApplyChanged += (_, _) => moments.Enqueue((discovery.ToolsFolderApplyInProgress, discovery.LastToolsFolderApply));
        var olderApply = await ui.InvokeAsync(() => discovery.ApplyCustomToolsFolderAsync(@"D:\Suite"));
        await runnerIsFree.Reached;

        var newerApply = await ui.InvokeAsync(() => discovery.ApplyCustomToolsFolderAsync(newerFolder));
        await AssertStaysInProgressAsync(Task.WhenAny(olderApply, newerApply));
        runnerIsFree.Open();
        var older = await olderApply.WaitAsync(Patience);
        var newer = await newerApply.WaitAsync(Patience);

        Assert.Equal((ToolsFolderApplyStatus.Applied, @"D:\Suite", ""), (older.Status, older.Folder, older.PreviousFolder));
        Assert.Equal((expected, @"D:\Suite"), (newer.Status, newer.PreviousFolder));
        Assert.Equal(expectedSetting, settings.Current.CustomToolsDirectory);
        await runner.FlushAsync();
        Assert.Equal(expectedSetting, settings.Current.CustomToolsDirectory);

        var history = moments.ToList();
        Assert.Equal((null, newer), history[^1]);
        Assert.All(history.SkipLast(1), moment => Assert.Equal(
            moment.Last is null ? (@"D:\Suite", null) : (newerFolder, older),
            (moment.InProgress?.Folder, moment.Last)));
        Assert.Contains((new ToolsFolderApply(newerFolder, ToolsFolderApplyStage.CheckingFolder), older), history);
    }

    [Fact]
    public async Task ToolsFolder_Apply_LetsOnlyTheNewestCallWait_ForASaveInProgress()
    {
        var runnerIsFree = new Gate();
        await using var runner = await StartSettingsRunnerAsync("", held: ("settings.patch", runnerIsFree));
        var ui = new FakeUiThread();
        var (settings, discovery) = MakeDiscovery(runner);
        var saving = await ui.InvokeAsync(() => discovery.ApplyCustomToolsFolderAsync(@"D:\Suite"));
        await runnerIsFree.Reached;

        var replaced = await ui.InvokeAsync(() => discovery.ApplyCustomToolsFolderAsync(""));
        using var cancel = new CancellationTokenSource();
        var cancelled = await ui.InvokeAsync(() => discovery.ApplyCustomToolsFolderAsync(@"D:\Old", cancel.Token));
        Assert.Equal(ToolsFolderApplyStatus.Superseded, (await replaced.WaitAsync(Patience)).Status);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.WaitAsync(Patience));
        Assert.Equal(@"D:\Suite", (await ui.InvokeAsync(() => discovery.ToolsFolderApplyInProgress))?.Folder);

        runnerIsFree.Open();
        var saved = await saving.WaitAsync(Patience);
        Assert.Equal(ToolsFolderApplyStatus.Applied, saved.Status);
        Assert.Equal((null, saved), await ui.InvokeAsync(() => (discovery.ToolsFolderApplyInProgress, discovery.LastToolsFolderApply)));
        Assert.Equal(@"D:\Suite", settings.Current.CustomToolsDirectory);
        Assert.Equal(1, runner.Count("settings.patch"));
    }

    [Fact]
    public async Task ToolsFolder_Apply_ReportsItsSave_WhenItIsCancelledTooLate()
    {
        var runnerIsFree = new Gate();
        await using var runner = await StartSettingsRunnerAsync(@"D:\Old", held: ("settings.patch", runnerIsFree));
        var (settings, discovery) = MakeDiscovery(runner);
        using var cancel = new CancellationTokenSource();
        var stillSaving = StageReachedAsync(discovery, ToolsFolderApplyStage.StillSaving);
        var apply = discovery.ApplyCustomToolsFolderAsync(@"D:\Suite", cancel.Token);
        await runnerIsFree.Reached;
        await stillSaving;

        cancel.Cancel();
        await AssertStaysInProgressAsync(apply);
        Assert.Equal(new ToolsFolderApply(@"D:\Suite", ToolsFolderApplyStage.StillSaving), discovery.ToolsFolderApplyInProgress);

        runnerIsFree.Open();
        var result = await apply.WaitAsync(Patience);
        Assert.Equal((ToolsFolderApplyStatus.Applied, @"D:\Old"), (result.Status, result.PreviousFolder));
        Assert.Equal(result, discovery.LastToolsFolderApply);
        Assert.Equal(@"D:\Suite", settings.Current.CustomToolsDirectory);
    }

    [Fact]
    public async Task ToolsFolder_Apply_SendsNothing_WhenItIsCancelledBehindAnotherSetting()
    {
        var runnerIsFree = new Gate();
        await using var runner = await StartSettingsRunnerAsync(@"D:\Old", held: ("pin.set", runnerIsFree));
        var (settings, discovery) = MakeDiscovery(runner);
        var pin = settings.SetPinnedAsync("du", true);
        await runnerIsFree.Reached;
        using var cancel = new CancellationTokenSource();
        var saving = StageReachedAsync(discovery, ToolsFolderApplyStage.StillSaving);
        var apply = discovery.ApplyCustomToolsFolderAsync(@"D:\Suite", cancel.Token);
        await saving;

        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => apply.WaitAsync(Patience));
        Assert.Null(discovery.ToolsFolderApplyInProgress);
        Assert.Null(discovery.LastToolsFolderApply);
        runnerIsFree.Open();
        await pin.WaitAsync(Patience);
        await runner.FlushAsync();
        Assert.Equal(0, runner.Count("settings.patch"));
    }

    [Fact]
    public async Task ToolsFolder_Apply_IsNotSaved_WhenANewerOneStartsRightAfterItsCheck()
    {
        await using var runner = await StartSettingsRunnerAsync("");
        var ui = new FakeUiThread();
        var share = new Gate();
        var discovery = MakeDiscovery(runner, DiskThatHolds((@"D:\Suite", share))).Discovery;
        var saving = new ConcurrentQueue<string>();
        discovery.ToolsFolderApplyChanged += (_, _) =>
        {
            if (discovery.ToolsFolderApplyInProgress is { Stage: ToolsFolderApplyStage.Saving } apply) saving.Enqueue(apply.Folder);
        };
        var older = await ui.InvokeAsync(() => discovery.ApplyCustomToolsFolderAsync(@"D:\Suite"));
        await share.Reached;

        var newer = await ui.InvokeAsync(() =>
        {
            share.Open();
            ui.StayBusyUntilWorkIsPosted();
            return discovery.ApplyCustomToolsFolderAsync(@"D:\Old");
        });

        Assert.Equal(ToolsFolderApplyStatus.Superseded, (await older.WaitAsync(Patience)).Status);
        Assert.Equal(ToolsFolderApplyStatus.Applied, (await newer.WaitAsync(Patience)).Status);
        Assert.Equal(new[] { @"D:\Old" }, saving);
        Assert.Equal(1, runner.Count("settings.patch"));
    }

    [Fact]
    public async Task ToolsFolder_Apply_CanBeFollowedByAnotherPage_AndLeavesTheUiThreadFree()
    {
        var runnerHasSaved = new TaskCompletionSource();
        await using var runner = await StartSettingsRunnerAsync(@"D:\Old", overrides: new()
        {
            ["settings.patch"] = async (conn, request, ct) =>
            {
                await runnerHasSaved.Task;
                await conn.SendOkAsync(request.Id, new HubSettings { CustomToolsDirectory = @"D:\Suite" }, ct);
            }
        });
        var ui = new FakeUiThread();
        var share = new Gate();
        var (settings, discovery) = MakeDiscovery(runner, DiskThatHolds((@"D:\Suite", share)));
        var raisedOnUi = new ConcurrentQueue<(string Event, bool OnUi)>();
        discovery.ToolsFolderApplyChanged += (_, _) => raisedOnUi.Enqueue(("apply", ui.IsCurrent));
        settings.SettingsChanged += (_, _) => raisedOnUi.Enqueue(("settings", ui.IsCurrent));
        discovery.Changed += (_, _) => raisedOnUi.Enqueue(("catalog", ui.IsCurrent));

        var apply = await ui.InvokeAsync(() => discovery.ApplyCustomToolsFolderAsync(@" D:\Suite "));
        await share.Reached;
        Assert.Equal(
            new ToolsFolderApply(@"D:\Suite", ToolsFolderApplyStage.CheckingFolder),
            await ui.InvokeAsync(() => discovery.ToolsFolderApplyInProgress));

        var stillSaving = StageReachedAsync(discovery, ToolsFolderApplyStage.StillSaving);
        share.Open();
        await stillSaving;
        runnerHasSaved.SetResult();
        var result = await apply.WaitAsync(Patience);
        Assert.Null(discovery.ToolsFolderApplyInProgress);
        Assert.Same(result, discovery.LastToolsFolderApply);
        Assert.All(raisedOnUi, raised => Assert.True(raised.OnUi, raised.Event));
        Assert.Equal(new[] { "apply", "catalog", "settings" }, raisedOnUi.Select(raised => raised.Event).Distinct().Order());
    }

    [Fact]
    public async Task ToolsFolder_Apply_WaitsForASlowSave_AndUsesTheCatalogThatCameWithIt()
    {
        var shareAnswers = new TaskCompletionSource();
        await using var runner = await StartSettingsRunnerAsync(@"D:\Old", overrides: new()
        {
            ["settings.patch"] = async (conn, request, ct) =>
            {
                await shareAnswers.Task;
                var saved = new HubSettings { CustomToolsDirectory = @"D:\Suite" };
                await conn.SendEventAsync("catalog.changed", SnapshotOf(@"D:\Suite\pslist64.exe", @"D:\Suite\du64.exe"), ct);
                await conn.SendEventAsync("settings.changed", saved, ct);
                await conn.SendOkAsync(request.Id, saved, ct);
            }
        });
        var discovery = MakeDiscovery(runner).Discovery;
        var stages = new ConcurrentQueue<ToolsFolderApplyStage?>();
        discovery.ToolsFolderApplyChanged += (_, _) => stages.Enqueue(discovery.ToolsFolderApplyInProgress?.Stage);
        var stillSaving = StageReachedAsync(discovery, ToolsFolderApplyStage.StillSaving);

        var apply = discovery.ApplyCustomToolsFolderAsync(@"D:\Suite");
        await stillSaving;
        await (await runner.Connection).SendEventAsync("settings.changed", new HubSettings
        {
            CustomToolsDirectory = @"D:\Old",
            PinnedToolIds = ["du"]
        });
        Assert.False(apply.IsCompleted);
        shareAnswers.SetResult();
        var result = await apply.WaitAsync(Patience);

        Assert.Equal(ToolsFolderApplyStatus.Applied, result.Status);
        Assert.True(result.CanRevert);
        Assert.Contains("Tools found: 2", result.Message);
        Assert.Equal(
            new ToolsFolderApplyStage?[]
            {
                ToolsFolderApplyStage.CheckingFolder, ToolsFolderApplyStage.Saving, ToolsFolderApplyStage.StillSaving, null
            },
            stages);
        await runner.FlushAsync();
        Assert.Equal(0, runner.Count("tools.rescan"));
    }

    [Theory]
    [InlineData(@"D:\Suite", ToolsFolderApplyStatus.Applied)]
    [InlineData(@"D:\Old", ToolsFolderApplyStatus.SaveFailed)]
    public async Task ToolsFolder_Apply_LetsTheNextSettingsDecide_WhenTheAnswerIsLost(string savedFolder, ToolsFolderApplyStatus expected)
    {
        await using var runner = await StartSettingsRunnerAsync(@"D:\Old", overrides: new()
        {
            ["settings.patch"] = (conn, request, ct) => conn.SendErrorAsync(request.Id, "timeout", "Request 'settings.patch' timed out.", ct)
        });
        var discovery = MakeDiscovery(runner).Discovery;
        var stillSaving = StageReachedAsync(discovery, ToolsFolderApplyStage.StillSaving);

        var apply = discovery.ApplyCustomToolsFolderAsync(@"D:\Suite");
        await stillSaving;
        Assert.False(apply.IsCompleted);
        var connection = await runner.Connection;
        for (int sent = 0; sent < 100 && !apply.IsCompleted; sent++)
        {
            await connection.SendEventAsync("settings.changed", new HubSettings { CustomToolsDirectory = savedFolder });
            await Task.WhenAny(apply, Task.Delay(50));
        }

        Assert.Equal(expected, (await apply.WaitAsync(Patience)).Status);
    }

    [Fact]
    public async Task ToolsFolder_Apply_LetsTheReconnectDecide_WhenTheConnectionDropsDuringTheSave()
    {
        await using var runner = await FakeRunner.StartAsync(
            connection => MockRunnerPipeServer.DefaultHelloPayload(
                settings: new HubSettings { CustomToolsDirectory = connection == 1 ? @"D:\Old" : @"D:\Suite" },
                catalog: SnapshotOf(@"D:\Suite\pslist64.exe")),
            new()
            {
                ["settings.patch"] = (conn, _, _) =>
                {
                    conn.Disconnect();
                    return Task.CompletedTask;
                }
            });

        var result = await MakeDiscovery(runner).Discovery.ApplyCustomToolsFolderAsync(@"D:\Suite").WaitAsync(Patience);

        Assert.Equal(ToolsFolderApplyStatus.Applied, result.Status);
        Assert.Equal(@"D:\Old", result.PreviousFolder);
    }

    [Fact]
    public async Task ToolsFolder_Apply_SavesThenRescans_AndCanBeReverted()
    {
        await using var runner = await StartSettingsRunnerAsync(@"D:\Old");
        var (settings, discovery) = MakeDiscovery(runner);

        var applied = await discovery.ApplyCustomToolsFolderAsync(@" D:\Suite ");

        Assert.Equal(ToolsFolderApplyStatus.Applied, applied.Status);
        Assert.True(applied.IsApplied);
        Assert.Equal(@"D:\Old", applied.PreviousFolder);
        Assert.True(applied.CanRevert);
        Assert.Equal(@"D:\Suite", settings.Current.CustomToolsDirectory);
        Assert.NotNull(discovery.FindTool("pslist64"));
        Assert.Equal(new[] { "settings.patch", "tools.rescan" }, runner.Requests.Select(r => r.Type));

        var reverted = await discovery.ApplyCustomToolsFolderAsync(applied.PreviousFolder);
        Assert.True(reverted.IsApplied);
        Assert.Equal(@"D:\Old", settings.Current.CustomToolsDirectory);

        Assert.True((await discovery.ApplyCustomToolsFolderAsync("")).IsApplied);
        Assert.Equal("", settings.Current.CustomToolsDirectory);
        Assert.False((await discovery.ApplyCustomToolsFolderAsync("")).CanRevert);
    }

    [Theory]
    [InlineData(@"D:\Old")]
    [InlineData("")]
    [InlineData(@"D:\Nowhere")]
    [InlineData(@"D:\Documents")]
    [InlineData(@"Tools\Sysinternals")]
    public async Task ToolsFolder_Revert_RestoresTheEarlierValue_EvenOneThatWouldBeRejectedNow(string earlier)
    {
        await using var runner = await StartSettingsRunnerAsync(earlier);
        var (settings, discovery) = MakeDiscovery(runner);
        var applied = await discovery.ApplyCustomToolsFolderAsync(@"D:\Suite");
        Assert.True(applied.CanRevert);

        var reverted = await discovery.ApplyCustomToolsFolderAsync(applied.PreviousFolder);

        Assert.True(reverted.IsApplied);
        Assert.Equal(earlier, settings.Current.CustomToolsDirectory);
        Assert.Equal(@"D:\Suite", reverted.PreviousFolder);
    }

    [Theory]
    [InlineData(@"D:\Nowhere", ToolsFolderApplyStatus.Rejected)]
    [InlineData(@"D:\Old", ToolsFolderApplyStatus.SaveFailed)]
    [InlineData(@"D:\Suite", ToolsFolderApplyStatus.Applied)]
    public async Task ToolsFolder_Revert_StillWorks_AfterALaterAttemptChangedNothing(string laterFolder, ToolsFolderApplyStatus laterStatus)
    {
        await using var runner = await StartSettingsRunnerAsync(@"\\nas\tools", refusedFolder: @"D:\Old");
        var (settings, discovery) = MakeDiscovery(runner);
        Assert.Null(discovery.RevertibleToolsFolderApply);
        var applied = await discovery.ApplyCustomToolsFolderAsync(@"D:\Suite");
        Assert.Equal(laterStatus, (await discovery.ApplyCustomToolsFolderAsync(laterFolder)).Status);

        Assert.Equal(applied, discovery.RevertibleToolsFolderApply);
        var reverted = await discovery.ApplyCustomToolsFolderAsync(applied.PreviousFolder);

        Assert.True(reverted.IsApplied);
        Assert.Equal(@"\\nas\tools", settings.Current.CustomToolsDirectory);
        Assert.Equal(reverted, discovery.RevertibleToolsFolderApply);
    }

    [Fact]
    public async Task ToolsFolder_IsCheckedAgain_OnceItIsNoLongerTheValueToRevertTo()
    {
        await using var runner = await StartSettingsRunnerAsync(@"D:\Nowhere");
        var (settings, discovery) = MakeDiscovery(runner);
        await discovery.ApplyCustomToolsFolderAsync(@"D:\Suite");
        await discovery.ApplyCustomToolsFolderAsync(@"D:\Old");

        var result = await discovery.ApplyCustomToolsFolderAsync(@"D:\Nowhere");

        Assert.Equal(ToolsFolderApplyStatus.Rejected, result.Status);
        Assert.Equal(@"D:\Old", settings.Current.CustomToolsDirectory);
    }

    [Fact]
    public async Task ToolsFolder_CannotBeReverted_OnceSomethingElseChangedTheSetting()
    {
        await using var runner = await StartSettingsRunnerAsync(@"D:\Nowhere");
        var discovery = MakeDiscovery(runner).Discovery;
        var applied = await discovery.ApplyCustomToolsFolderAsync(@"D:\Suite");
        Assert.Equal(applied, discovery.RevertibleToolsFolderApply);

        await (await runner.Connection).SendEventAsync("settings.changed", new HubSettings { CustomToolsDirectory = @"D:\Elsewhere" });
        await runner.FlushAsync();

        Assert.Null(discovery.RevertibleToolsFolderApply);
        Assert.Equal(ToolsFolderApplyStatus.Rejected, (await discovery.ApplyCustomToolsFolderAsync(applied.PreviousFolder)).Status);
    }

    [Theory]
    [InlineData(@"D:\Documents")]
    [InlineData(@"D:\Nowhere")]
    [InlineData("Suite")]
    public async Task ToolsFolder_Apply_ChangesNothing_WhenTheFolderIsRejected(string candidate)
    {
        await using var runner = await StartSettingsRunnerAsync(@"D:\Old");
        var (settings, discovery) = MakeDiscovery(runner);

        var result = await discovery.ApplyCustomToolsFolderAsync(candidate);

        Assert.Equal(ToolsFolderApplyStatus.Rejected, result.Status);
        Assert.False(result.CanRevert);
        Assert.NotEmpty(result.Message);
        Assert.Equal(result, discovery.LastToolsFolderApply);
        Assert.Equal(@"D:\Old", settings.Current.CustomToolsDirectory);
        await runner.FlushAsync();
        Assert.Equal(new[] { "ping" }, runner.Requests.Select(r => r.Type));
    }

    [Fact]
    public async Task ToolsFolder_IsLockedWhileElevated()
    {
        await using var elevated = await StartSettingsRunnerAsync(@"D:\Old", isElevated: true);
        var (_, discovery) = MakeDiscovery(elevated);

        Assert.True(discovery.IsCustomToolsFolderIgnored);
        var result = await discovery.ApplyCustomToolsFolderAsync(@"D:\Suite");
        Assert.Equal(ToolsFolderApplyStatus.IgnoredWhileElevated, result.Status);
        Assert.Equal(SysinternalsDiscoveryService.CustomToolsFolderIgnoredMessage, result.Message);
        Assert.Empty(elevated.Requests);

        await using var unelevated = await StartSettingsRunnerAsync(@"D:\Old");
        Assert.False(MakeDiscovery(unelevated).Discovery.IsCustomToolsFolderIgnored);
    }

    [Theory]
    [InlineData("settings.patch", ToolsFolderApplyStatus.SaveFailed, false)]
    [InlineData("tools.rescan", ToolsFolderApplyStatus.AppliedWithoutRescan, true)]
    public async Task ToolsFolder_Apply_ReportsWhichStepFailed(string failingRequest, ToolsFolderApplyStatus expected, bool canRevert)
    {
        await using var runner = await StartSettingsRunnerAsync(@"D:\Old", overrides: new()
        {
            [failingRequest] = (conn, request, ct) => conn.SendErrorAsync(request.Id, "settings_error", "disk full", ct)
        });

        var (settings, discovery) = MakeDiscovery(runner);
        var result = await discovery.ApplyCustomToolsFolderAsync(@"D:\Suite");

        Assert.Equal(expected, result.Status);
        Assert.Equal(canRevert, result.CanRevert);
        Assert.Equal(@"D:\Old", result.PreviousFolder);
        Assert.Equal(canRevert ? @"D:\Suite" : @"D:\Old", settings.Current.CustomToolsDirectory);
    }

    /// <summary>A class of its own, so that its long wait runs beside the other tests.</summary>
    public sealed class SlowSave
    {
        [Fact]
        public async Task ToolsFolder_Apply_SaysThatItIsStillSaving_AfterTwoSeconds()
        {
            var runnerIsFree = new Gate();
            await using var runner = await StartSettingsRunnerAsync("", held: ("settings.patch", runnerIsFree));
            var settings = new SettingsService(runner.Client, runner.Hello.Settings);
            var discovery = new SysinternalsDiscoveryService(runner.Client, settings, runner.Hello.Catalog, folderReader: Disk);
            var stillSaving = StageReachedAsync(discovery, ToolsFolderApplyStage.StillSaving);
            var waited = Stopwatch.StartNew();

            var apply = discovery.ApplyCustomToolsFolderAsync(@"D:\Suite");
            await stillSaving;

            Assert.InRange(waited.Elapsed.TotalSeconds, 1.5, 4);
            runnerIsFree.Open();
            Assert.Equal(ToolsFolderApplyStatus.Applied, (await apply.WaitAsync(Patience)).Status);
        }
    }

    /// <summary>A class of its own, so that its long wait runs beside the other tests.</summary>
    public sealed class SlowRescan
    {
        [Fact]
        public async Task Rescan_AndAFolderChange_WaitLongerThanTheLimitOfOtherRequests()
        {
            var limitOfOtherRequests = TimeSpan.FromSeconds(10);
            await using var runner = await StartSettingsRunnerAsync(@"D:\Suite", overrides: new()
            {
                ["tools.rescan"] = async (conn, request, ct) =>
                {
                    await Task.Delay(limitOfOtherRequests + TimeSpan.FromMilliseconds(500), ct);
                    await conn.SendEventAsync("catalog.changed", SnapshotOf(@"D:\Suite\du64.exe"), ct);
                    await conn.SendOkAsync(request.Id, SnapshotOf(@"D:\Suite\du64.exe"), ct);
                }
            });
            var discovery = MakeDiscovery(runner).Discovery;

            var rescan = discovery.RescanAsync();
            var apply = discovery.ApplyCustomToolsFolderAsync(@"D:\Suite");

            Assert.True(await rescan.WaitAsync(limitOfOtherRequests + Patience));
            Assert.Equal(ToolsFolderApplyStatus.Applied, (await apply.WaitAsync(Patience)).Status);
            Assert.NotNull(discovery.FindTool("du64"));
        }
    }

    [Fact]
    public async Task Rescan_IsJoinedByEveryCallWhileItRuns_AndSaysSoOnTheUiThread()
    {
        var runnerIsFree = new Gate();
        await using var runner = await StartSettingsRunnerAsync("", held: ("tools.rescan", runnerIsFree));
        var ui = new FakeUiThread();
        var discovery = MakeDiscovery(runner).Discovery;
        var changes = new ConcurrentQueue<(bool IsRescanning, int Tools, bool OnUi)>();
        discovery.IsRescanningChanged += (_, _) => changes.Enqueue((discovery.IsRescanning, discovery.Tools.Count, ui.IsCurrent));
        Assert.False(discovery.IsRescanning);

        var first = await ui.InvokeAsync(() => discovery.RescanAsync());
        await runnerIsFree.Reached;
        using var cancel = new CancellationTokenSource();
        var impatient = await ui.InvokeAsync(() => discovery.RescanAsync(cancel.Token));
        var second = await ui.InvokeAsync(() => discovery.RescanAsync());
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => impatient.WaitAsync(Patience));
        Assert.True(discovery.IsRescanning);

        runnerIsFree.Open();
        Assert.True(await first.WaitAsync(Patience));
        Assert.True(await second.WaitAsync(Patience));
        Assert.False(discovery.IsRescanning);
        Assert.Equal(new[] { (true, 0, true), (false, 1, true) }, changes);
        Assert.Equal(1, runner.Count("tools.rescan"));

        Assert.True(await discovery.RescanAsync().WaitAsync(Patience));
        Assert.Equal(2, runner.Count("tools.rescan"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Rescan_Fails_WhenTheConnectionDropsOrTheRunnerSaysSo(bool connectionDrops)
    {
        await using var runner = await StartSettingsRunnerAsync("", overrides: new()
        {
            ["tools.rescan"] = async (conn, request, ct) =>
            {
                if (connectionDrops) conn.Disconnect();
                else await conn.SendErrorAsync(request.Id, "internal", "no", ct);
            }
        });
        var discovery = MakeDiscovery(runner).Discovery;
        var changes = new ConcurrentQueue<bool>();
        discovery.IsRescanningChanged += (_, _) => changes.Enqueue(discovery.IsRescanning);

        Assert.False(await discovery.RescanAsync().WaitAsync(Patience));

        Assert.False(discovery.IsRescanning);
        Assert.Equal(new[] { true, false }, changes);
    }

    private static Task NextChange(SysinternalsDiscoveryService discovery)
    {
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        discovery.Changed += (_, _) => changed.TrySetResult();
        return changed.Task;
    }

    private static RunnerDiscoverySnapshot SnapshotWith(params (string Path, RunnerElevationDto Elevation)[] tools)
    {
        var snapshot = SnapshotOf(tools.Select(tool => tool.Path).ToArray());
        foreach (var (dto, (_, elevation)) in snapshot.Tools.Zip(tools)) dto.Elevation = elevation;
        return snapshot;
    }

    [Fact]
    public async Task Elevation_IsWhatTheRunnerSaid_AndStillChecking_UntilItHasCheckedTheFiles()
    {
        const string reason = "SysHub can't run du as administrator, because a reason.";
        var notChecked = Verdict(RunnerElevationDto.UncheckedState);
        await using var runner = await FakeRunner.StartAsync(MockRunnerPipeServer.DefaultHelloPayload(
            catalog: SnapshotWith((@"C:\Program Files\Sysinternals\pslist.exe", notChecked), (@"C:\Program Files\Sysinternals\du.exe", notChecked))));
        var discovery = MakeDiscovery(runner).Discovery;
        ElevationEligibility[] Ask() =>
        [
            discovery.EvaluateElevation(discovery.FindTool("pslist")!),
            discovery.EvaluateElevation(discovery.FindTool("du")!),
            discovery.EvaluateInstalledToolsElevation()
        ];

        var whileChecking = Ask();
        Assert.All(whileChecking, answer => Assert.Equal(ElevationRefusal.StillChecking, answer.Refusal));
        Assert.All(whileChecking, answer => Assert.NotEmpty(answer.Message));

        var answered = NextChange(discovery);
        await (await runner.Connection).SendEventAsync("catalog.changed", SnapshotWith(
            (@"C:\Program Files\Sysinternals\pslist.exe", Verdict(RunnerElevationDto.AllowedState)),
            (@"C:\Program Files\Sysinternals\du.exe", Verdict(RunnerElevationDto.RefusedState, reason: reason))));
        await answered.WaitAsync(Patience);

        Assert.Equal(
            new[] { ElevationEligibility.Allowed, new(ElevationRefusal.Untrusted, reason), new(ElevationRefusal.Untrusted, reason) },
            Ask());
    }

    [Fact]
    public async Task LaunchElevation_FollowsTheSettingTheRunnerAndItsAnswer()
    {
        RunnerDiscoverySnapshot Catalog(bool isElevated)
        {
            var snapshot = SnapshotWith(
                (@"C:\Program Files\Sysinternals\pslist.exe", Verdict(RunnerElevationDto.AllowedState)),
                (@"C:\Program Files\Sysinternals\du.exe", Verdict(RunnerElevationDto.RefusedState, reason: "A reason.")));
            snapshot.InstallInfo!.IsRunningElevated = isElevated;
            return snapshot;
        }
        await using var runner = await FakeRunner.StartAsync(MockRunnerPipeServer.DefaultHelloPayload(catalog: Catalog(isElevated: false)));
        var (settings, discovery) = MakeDiscovery(runner);
        var connection = await runner.Connection;
        (LaunchElevation, LaunchElevation) PslistAndDu()
            => (discovery.FindTool("pslist")!.LaunchElevation, discovery.FindTool("du")!.LaunchElevation);

        Assert.Equal((LaunchElevation.OnRequest, LaunchElevation.OnRequest), PslistAndDu());

        var labels = new ConcurrentQueue<string?>();
        discovery.FindTool("pslist")!.PropertyChanged += (_, change) => labels.Enqueue(change.PropertyName);
        var saved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        settings.SettingsChanged += (_, _) => saved.TrySetResult();
        await connection.SendEventAsync("settings.changed", new HubSettings { DefaultRunElevated = true });
        await saved.Task.WaitAsync(Patience);
        Assert.Equal((LaunchElevation.ByDefault, LaunchElevation.OnRequest), PslistAndDu());
        Assert.Contains(nameof(ToolInfo.PrimaryActionLabel), labels);

        var elevated = NextChange(discovery);
        await connection.SendEventAsync("catalog.changed", Catalog(isElevated: true));
        await elevated.WaitAsync(Patience);
        Assert.Equal((LaunchElevation.Always, LaunchElevation.Always), PslistAndDu());
    }

    [Fact]
    public async Task Elevation_OfAToolThatIsNotInstalled_SaysSo()
    {
        await using var runner = await FakeRunner.StartAsync();
        var discovery = MakeDiscovery(runner).Discovery;

        Assert.Equal(ElevationRefusal.FileNotFound, discovery.EvaluateInstalledToolsElevation().Refusal);
        Assert.Equal(ElevationRefusal.FileNotFound, discovery.EvaluateElevation(MakeTool("gone")).Refusal);
    }

    [Fact]
    public async Task ToolsFolder_Apply_IsNotCalledFailed_WhenThePipeClosesAfterTheRunnerReadTheSave()
    {
        await using var runner = await StartSettingsRunnerAsync(@"D:\Old", overrides: new()
        {
            ["settings.patch"] = async (conn, request, ct) =>
            {
                await conn.SendErrorAsync(request.Id, "io_error", "Cannot access a closed pipe.", ct);
                await conn.SendEventAsync("settings.changed", new HubSettings { CustomToolsDirectory = @"D:\Suite" }, ct);
            }
        });
        var result = await MakeDiscovery(runner).Discovery.ApplyCustomToolsFolderAsync(@"D:\Suite").WaitAsync(Patience);
        Assert.True(result.IsApplied, result.Message);
    }

    [Fact]
    public async Task ToolsFolder_Apply_Ends_WhenTheSaveIsRefusedAtTheEndOfAReconnect()
    {
        var secondReady = new Gate();
        await using var runner = await FakeRunner.StartAsync(
            _ => MockRunnerPipeServer.DefaultHelloPayload(settings: new HubSettings { CustomToolsDirectory = @"D:\Old" }),
            new()
            {
                ["ui.ready"] = async (conn, request, ct) =>
                {
                    if (conn.ConnectionIndex == 2) await Task.Run(secondReady.Pass, ct);
                    await conn.SendOkAsync(request.Id, ct: ct);
                }
            });
        await runner.Client.SendUiReadyAsync(1);
        var discovery = MakeDiscovery(runner).Discovery;
        await runner.DropConnectionAsync();
        await secondReady.Reached;

        var stillSaving = StageReachedAsync(discovery, ToolsFolderApplyStage.StillSaving);
        var apply = discovery.ApplyCustomToolsFolderAsync(@"D:\Suite");
        await Task.WhenAny(stillSaving, apply);
        secondReady.Open();

        Assert.Equal(ToolsFolderApplyStatus.SaveFailed, (await apply.WaitAsync(Patience)).Status);
    }

    [Fact]
    public async Task Rescan_CanRunAgain_AfterAListenerThrew()
    {
        await using var runner = await StartSettingsRunnerAsync("");
        var discovery = MakeDiscovery(runner).Discovery;
        bool hasThrown = false;
        discovery.IsRescanningChanged += (_, _) =>
        {
            if (hasThrown) return;
            hasThrown = true;
            throw new InvalidOperationException("page is gone");
        };

        Assert.True(await discovery.RescanAsync().WaitAsync(Patience));
        Assert.False(discovery.IsRescanning);
        Assert.True(await discovery.RescanAsync().WaitAsync(Patience));
    }

    [Fact]
    public async Task ToolsFolder_Apply_ReportsScanningStageDuringRescan_AndTracksCatalogCurrency()
    {
        var rescanGate = new Gate();
        await using var runner = await StartSettingsRunnerAsync(@"D:\Old", overrides: new()
        {
            ["settings.patch"] = (conn, request, ct) =>
                conn.SendOkAsync(request.Id, new HubSettings { CustomToolsDirectory = @"D:\Suite" }, ct),
            ["tools.rescan"] = async (conn, request, ct) =>
            {
                await Task.Run(rescanGate.Pass, ct);
                await conn.SendErrorAsync(request.Id, "rescan_failed", "scan failed", ct);
            }
        });
        var discovery = MakeDiscovery(runner).Discovery;
        var stages = new ConcurrentQueue<ToolsFolderApplyStage?>();
        discovery.ToolsFolderApplyChanged += (_, _) => stages.Enqueue(discovery.ToolsFolderApplyInProgress?.Stage);

        var apply = discovery.ApplyCustomToolsFolderAsync(@"D:\Suite");
        await rescanGate.Reached;
        Assert.Equal(ToolsFolderApplyStage.Scanning, discovery.ToolsFolderApplyInProgress?.Stage);
        rescanGate.Open();

        var result = await apply.WaitAsync(Patience);
        Assert.Equal(ToolsFolderApplyStatus.AppliedWithoutRescan, result.Status);
        Assert.False(discovery.IsCatalogCurrentForLastApply);

        await (await runner.Connection).SendEventAsync("catalog.changed", SnapshotOf(@"D:\Suite\pslist.exe"));
        await runner.FlushAsync();
        Assert.True(discovery.IsCatalogCurrentForLastApply);
    }

    [Fact]
    public async Task TerminatedRunner_StartInlineRunAndAcquire_ReportConnectionLostNotReconnecting()
    {
        await using var runner = await FakeRunner.StartAsync(connection => MockRunnerPipeServer.DefaultHelloPayload(
            protocolVersion: connection == 1 ? RunnerProtocol.ProtocolVersion : RunnerProtocol.ProtocolVersion + 1));
        var launcher = new ToolLauncherService(runner.Client);
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runner.Client.ConnectionLostPermanently += () => lost.TrySetResult();

        await runner.DropConnectionAsync();
        await lost.Task.WaitAsync(Patience);

        var run = launcher.StartInlineRun(MakeTool("procdump"), "-ma 1");
        var install = await launcher.StartAcquireAsync(AcquireEdition.Store, upgrade: false);

        Assert.False(run.Started);
        Assert.DoesNotContain("reconnecting", run.RefusalMessage!, StringComparison.OrdinalIgnoreCase);
        Assert.False(install.Success);
        Assert.DoesNotContain("reconnecting", install.Message, StringComparison.OrdinalIgnoreCase);
    }
}
