using SysinternalsHub.Models;

namespace SysinternalsHub.Views;

public sealed record AllToolsNavigationArgs(
    SysinternalsCategory? Category = null,
    string? SearchQuery = null);

public sealed record ToolDetailNavigationArgs(
    string ToolId,
    string? AutoRunArguments = null);
