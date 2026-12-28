using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json.Nodes;
using HammerMcp.Server.Adapter;

namespace HammerMcp.Tests;

[SupportedOSPlatform("windows")]
public sealed class AdapterClientLifecycleTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReloadRequiresExplicitNativeByeRatherThanJustPipeClosure(bool bye)
    {
        if (!OperatingSystem.IsWindows()) { Assert.SkipWhen(true, "Adapter transport is Windows-only."); return; }
        using var pipe = Pipe(out int pid);
        var serving = Task.Run(async () =>
        {
            await pipe.WaitForConnectionAsync(TestContext.Current.CancellationToken);
            using var reader = Reader(pipe);
            await Write(pipe, Hello(pid));
            var command = JsonNode.Parse((await reader.ReadLineAsync(TestContext.Current.CancellationToken))!)!;
            Assert.Equal("unload", (string?)command["cmd"]);
            if (bye) await Write(pipe, "{\"type\":\"bye\"}");
            pipe.Disconnect();
        }, TestContext.Current.CancellationToken);
        await using var client = await AdapterClient.ConnectAsync(pid, TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        using var reservation = client.TryReserveRefresh();
        Assert.NotNull(reservation);
        if (bye) await client.UnloadWithByeAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        else await Assert.ThrowsAsync<IOException>(() => client.UnloadWithByeAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken));
        await serving;
    }

    [Fact]
    public async Task ReleasingOwnedClientClosesOnlyThePipeWithoutSendingUnload()
    {
        if (!OperatingSystem.IsWindows()) { Assert.SkipWhen(true, "Adapter transport is Windows-only."); return; }
        using var pipe = Pipe(out int pid);
        var serving = Task.Run(async () =>
        {
            await pipe.WaitForConnectionAsync(TestContext.Current.CancellationToken);
            using var reader = Reader(pipe);
            await Write(pipe, Hello(pid));
            return await reader.ReadLineAsync(TestContext.Current.CancellationToken);
        }, TestContext.Current.CancellationToken);
        var client = await AdapterClient.ConnectAsync(pid, TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        await client.DisposeAsync();
        Assert.Null(await serving); // EOF, no unload command; the native worker may accept another client.
    }

    [Fact]
    public async Task ReservationAtomicallyRefusesInFlightAndNewNativeRequests()
    {
        if (!OperatingSystem.IsWindows()) { Assert.SkipWhen(true, "Adapter transport is Windows-only."); return; }
        using var pipe = Pipe(out int pid);
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var serving = Task.Run(async () =>
        {
            await pipe.WaitForConnectionAsync(TestContext.Current.CancellationToken);
            using var reader = Reader(pipe);
            await Write(pipe, Hello(pid));
            var request = JsonNode.Parse((await reader.ReadLineAsync(TestContext.Current.CancellationToken))!)!;
            received.SetResult();
            await release.Task.WaitAsync(TestContext.Current.CancellationToken);
            await Write(pipe, new JsonObject { ["type"] = "frame", ["id"] = (string?)request["id"] }.ToJsonString());
            await reader.ReadLineAsync(TestContext.Current.CancellationToken);
        }, TestContext.Current.CancellationToken);
        await using var client = await AdapterClient.ConnectAsync(pid, TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        var request = client.RequestAsync(new JsonObject { ["cmd"] = "scene_read" }, TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        await received.Task.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Null(client.TryReserveRefresh());
        release.SetResult();
        Assert.Equal("frame", (string?)(await request)["type"]);
        using var reservation = client.TryReserveRefresh();
        Assert.NotNull(reservation);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.RequestAsync(new JsonObject { ["cmd"] = "scene_read" }, TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken));
        await client.DisposeAsync();
        await serving;
    }

    private static NamedPipeServerStream Pipe(out int pid)
    {
        // A synthetic identifier far beyond Windows process IDs: never contacts a real editor or its pipe.
        pid = Random.Shared.Next(1000000000, int.MaxValue);
        return new(AdapterClient.PipeName(pid), PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
    }
    private static StreamReader Reader(Stream pipe) => new(pipe, new UTF8Encoding(false), false, 4096, leaveOpen: true);
    private static async Task Write(Stream pipe, string line)
    {
        await pipe.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"), TestContext.Current.CancellationToken);
        await pipe.FlushAsync(TestContext.Current.CancellationToken);
    }
    private static string Hello(int pid) => new JsonObject
    { ["type"] = "hello", ["adapter"] = "x64", ["version"] = "1.0.0", ["pid"] = pid, ["build"] = "test", ["editorSha256"] = "test" }.ToJsonString();
}
