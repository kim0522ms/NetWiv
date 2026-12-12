namespace NetWiv.Toolchain;

internal static class ToolchainEntryPoint
{
    private static async Task<int> Main(string[] args)
    {
        using var cancellation = new CancellationTokenSource();
        Console.CancelKeyPress += (_, eventArgs) => { eventArgs.Cancel = true; cancellation.Cancel(); };
        return await ToolchainCli.RunAsync(args, cancellation.Token);
    }
}
