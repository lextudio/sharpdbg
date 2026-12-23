using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;

// Each agent has its own Platform, whose log is not available in the host-side transport test.
internal static class Platform { internal static void Log(int priority, string message) { } }

public sealed class DeviceDapServerTests
{
    [Fact]
    public async Task SessionRequiresTokenAndReleasesStartupWhenAttachFails()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
        using var accepted = await listener.AcceptTcpClientAsync();
        using var stream = client.GetStream();
        int factoryCalls = 0, readyCalls = 0;
        var server = new DeviceDapServer(accepted.GetStream(), "secret", Path.GetTempPath(),
            () => { factoryCalls++; throw new InvalidOperationException("factory failed"); }, () => readyCalls++);
        Task running = server.RunAsync();
        var response = await Request(stream, 1, "initialize", new JsonObject());
        Assert.True((bool?)response["success"]);
        response = await Request(stream, 2, "threads", new JsonObject());
        Assert.False((bool?)response["success"]);
        Assert.Equal("Attach with a valid session token first.", (string?)response["message"]);
        response = await Request(stream, 3, "attach", new JsonObject { ["sessionToken"] = "错误" });
        Assert.False((bool?)response["success"]);
        Assert.Equal("Invalid debug session token.", (string?)response["message"]);
        Assert.Equal(0, factoryCalls);
        response = await Request(stream, 4, "attach", new JsonObject { ["sessionToken"] = "secret" });
        Assert.True((bool?)response["success"]);
        response = await Request(stream, 5, "configurationDone", null);
        Assert.False((bool?)response["success"]);
        Assert.Contains("factory failed", (string?)response["message"]);
        // The client sees our message, not the library's "Internal Error - <exception.ToString()>" with a call stack.
        Assert.Equal("factory failed", (string?)response["message"]);
        Assert.DoesNotContain("Internal Error", response.ToJsonString());
        Assert.DoesNotContain("   at ", response.ToJsonString());
        Assert.Equal(1, factoryCalls);
        Assert.Equal(1, readyCalls);
        client.Close();
        await running.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(readyCalls >= 1);
    }

    [Fact]
    public async Task Initialize_SendsInitializedEventAfterTheResponse()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
        using var accepted = await listener.AcceptTcpClientAsync();
        using var stream = client.GetStream();
        var server = new DeviceDapServer(accepted.GetStream(), "secret", Path.GetTempPath(), () => throw new InvalidOperationException("not attached"), () => { });
        Task running = server.RunAsync();

        var response = await Request(stream, 1, "initialize", new JsonObject());
        Assert.True((bool?)response["success"]);
        // DAP requires the initialized event after the initialize response; the IDE waits for it before
        // sending setBreakpoints/configurationDone.
        var initialized = await Read(stream);
        Assert.Equal("event", (string?)initialized["type"]);
        Assert.Equal("initialized", (string?)initialized["event"]);

        client.Close();
        await running.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void SessionRejectsMissingToken(string? token)
    {
        Assert.Throws<ArgumentException>(() => new DeviceDapServer(Stream.Null, token!, Path.GetTempPath(), () => throw new InvalidOperationException(), () => { }));
    }

    // An Android app's assemblies are inside its APK: without the folder of their copies no breakpoint binds.
    [Fact]
    public void DebuggerGetsTheModuleDirectory()
    {
        var server = new DeviceDapServer(Stream.Null, "secret", "/data/modules", () => throw new InvalidOperationException("not attached"), () => { });
        const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
        var debugger = typeof(DeviceDapServer).GetField("debugger", Private)!.GetValue(server)!;
        Assert.Equal("/data/modules", debugger.GetType().GetField("_moduleDirectory", Private)!.GetValue(debugger));
    }

    [Theory]
    [InlineData(true, 5)]
    [InlineData(false, 4)]
    public async Task InitializeAdvertisesExceptionFiltersAndHonoursClientLineBase(bool oneBased, int line)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
        using var accepted = await listener.AcceptTcpClientAsync();
        using var stream = client.GetStream();
        var server = new DeviceDapServer(accepted.GetStream(), "secret", Path.GetTempPath(), () => throw new InvalidOperationException("not attached"), () => { });
        Task running = server.RunAsync();
        var initialize = await Request(stream, 1, "initialize", new JsonObject { ["linesStartAt1"] = oneBased, ["columnsStartAt1"] = oneBased });
        Assert.True((bool?)initialize["success"]);
        var filters = initialize["body"]!["exceptionBreakpointFilters"]!.AsArray().Select(f => (string?)f!["filter"]).ToArray();
        Assert.Equal(["all", "user-unhandled", "unhandled"], filters);
        Assert.True((bool?)(await Request(stream, 2, "attach", new JsonObject { ["sessionToken"] = "secret" }))["success"]);
        // The debugger is 1-based internally. A 0-based client sends and expects back line - 1.
        var response = await Request(stream, 3, "setBreakpoints", new JsonObject {
            ["source"] = new JsonObject { ["path"] = Path.Combine(Path.GetTempPath(), "BaseCheck.cs") },
            ["breakpoints"] = new JsonArray(new JsonObject { ["line"] = line }) });
        Assert.True((bool?)response["success"]);
        Assert.Equal(line, (int?)response["body"]!["breakpoints"]![0]!["line"]);
        client.Close();
        await running.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task ABreakpointWithAMessageLogs_AndTheOtherRequestsOfTheIdeAreKnown()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
        using var accepted = await listener.AcceptTcpClientAsync();
        using var stream = client.GetStream();
        var server = new DeviceDapServer(accepted.GetStream(), "secret", Path.GetTempPath(), () => throw new InvalidOperationException("not attached"), () => { });
        Task running = server.RunAsync();
        var initialize = await Request(stream, 1, "initialize", new JsonObject());
        Assert.True((bool?)initialize["body"]!["supportsExceptionInfoRequest"]);
        Assert.True((bool?)initialize["body"]!["supportsBreakpointLocationsRequest"]);
        Assert.True((bool?)(await Request(stream, 2, "attach", new JsonObject { ["sessionToken"] = "secret" }))["success"]);
        string path = Path.Combine(Path.GetTempPath(), "LogCheck.cs");
        var response = await Request(stream, 3, "setBreakpoints", new JsonObject {
            ["source"] = new JsonObject { ["path"] = path },
            ["breakpoints"] = new JsonArray(new JsonObject { ["line"] = 5, ["logMessage"] = "count is {count}" }, new JsonObject { ["line"] = 6, ["waitFor"] = "first" }) });
        Assert.True((bool?)response["success"]);
        const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
        var debugger = (SharpDbg.Infrastructure.Debugger.ManagedDebugger)typeof(DeviceDapServer).GetField("debugger", Private)!.GetValue(server)!;
        var manager = (SharpDbg.Infrastructure.Debugger.Breakpoints.BreakpointManager)debugger.GetType().GetField("_breakpointManager", Private)!.GetValue(debugger)!;
        var breakpoints = manager.GetAllBreakpoints().OrderBy(b => b.Id).ToArray();
        Assert.Equal("count is {count}", Assert.IsType<SharpDbg.Infrastructure.Debugger.Breakpoints.BreakpointAction.Log>(breakpoints[0].Action).Message);
        Assert.IsType<SharpDbg.Infrastructure.Debugger.Breakpoints.BreakpointAction.Stop>(breakpoints[1].Action);
        Assert.Equal("first", breakpoints[1].WaitFor);

        var locations = await Request(stream, 4, "breakpointLocations", new JsonObject { ["source"] = new JsonObject { ["path"] = path }, ["line"] = 5 });
        Assert.True((bool?)locations["success"], locations.ToJsonString());
        Assert.Empty(locations["body"]!["breakpoints"]!.AsArray());
        var unknown = await Request(stream, 5, "exceptionInfo", new JsonObject { ["threadId"] = 1 });
        Assert.False((bool?)unknown["success"]);
        Assert.DoesNotContain("not supported", (string?)unknown["message"]);
        client.Close();
        await running.WaitAsync(TimeSpan.FromSeconds(10));
    }

    static async Task<JsonObject> Request(Stream stream, int sequence, string command, JsonObject? args, List<JsonObject>? events = null)
    {
        var message = new JsonObject { ["type"] = "request", ["seq"] = sequence, ["command"] = command };
        if (args is not null) message["arguments"] = args;
        byte[] data = Encoding.UTF8.GetBytes(message.ToJsonString());
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"Content-Length: {data.Length}\r\n\r\n"));
        await stream.WriteAsync(data);
        // The server may interleave events (for example "initialized") with the response; skip them.
        events ??= [];
        while (true)
        {
            var received = await Read(stream);
            if ((string?)received["type"] == "response" && (int?)received["request_seq"] == sequence) return received;
            events.Add(received);
        }
    }
    static async Task<JsonObject> Read(Stream stream)
    {
        List<byte> header = [];
        byte[] one = new byte[1];
        while (true)
        {
            await stream.ReadExactlyAsync(one);
            header.Add(one[0]);
            int n = header.Count;
            if (n >= 4 && header[n - 4] == 13 && header[n - 3] == 10 && header[n - 2] == 13 && header[n - 1] == 10) break;
        }
        string line = Encoding.ASCII.GetString(header.ToArray()).Split("\r\n")[0];
        byte[] data = new byte[int.Parse(line.AsSpan("Content-Length:".Length).Trim())];
        await stream.ReadExactlyAsync(data);
        return (JsonObject)JsonNode.Parse(data)!;
    }
}
