using AwesomeAssertions;
using AwesomeAssertions.Execution;
using SharpDbg.Application.Protocol;
using SharpDbg.Cli.Tests.Helpers;
using SharpDbg.DapProtocol;
using SharpDbg.Infrastructure.Debugger;

namespace SharpDbg.Cli.Tests;

public class SnapshotTests(ITestOutputHelper testOutputHelper)
{
	private static readonly string MyClassFilePath = Path.JoinFromGitRoot("tests", "DebuggableConsoleApp", "MyClass.cs");

	[Fact]
	public async Task ASnapshot_ReportsTheStackAndTheVariables_WithoutStopping()
	{
		var (host, adapter, debuggee) = TestHelper.GetRunningDebugProtocolHost(testOutputHelper, startSuspended: true);
		using var _ = adapter;
		using var __ = new ProcessKiller(debuggee);
		using var ___ = host;
		await host.WithInitializeRequest().WithAttachRequest(debuggee.Id).WaitForInitializedEvent();
		host.WithBreakpointsRequest(MyClassFilePath,
				[
					new SharpDbgBreakpointRequest(12, Condition: "myInt == 5", Snapshot: true),
					new SharpDbgBreakpointRequest(15, Condition: "myInt == 4", LogMessage: "myInt={myInt}", Snapshot: true),
					new SharpDbgBreakpointRequest(22)
				], out var response)
			.WithConfigurationDoneRequest()
			.WithOptionalResumeRuntime(debuggee.Id, true);

		var stop = await host.WaitForStoppedEvent();
		using var assertionScope = new AssertionScope();
		stop.ReadStopInfo().line.Should().Be(22);

		var snapshot = host.ReceivedEvents.OfType<SnapshotTakenEvent>().Should().ContainSingle("the other condition does not hold").Subject;
		(snapshot.BreakpointId, snapshot.HitCount, snapshot.ThreadId).Should().Be((response.Breakpoints[1].Id!.Value, 1, stop.ThreadId!.Value));
		snapshot.StackFrames[0].Name.Should().Contain("MyMethod");
		(snapshot.StackFrames[0].Path, snapshot.StackFrames[0].Line).Should().Be((MyClassFilePath, 15));
		snapshot.StackFrames[1].Name.Should().Contain("Main");

		var variables = snapshot.Variables.ToDictionary(variable => variable.Name);
		(variables["myInt"].Value, variables["myInt"].Type, variables["myInt"].Variables).Should().Be(("4", "int", null));
		variables["structVar"].Variables!.Should().Contain(member => member.Name == "Name" && member.Value == "\"StructName\"");
		// Two levels of members
		var list = variables["this"].Variables!.Single(member => member.Name == "_intList");
		list.Value.Should().Be("Count = 4");
		list.Variables.Should().Contain(member => member.Name == "[3]" && member.Value == "25");
		variables["this"].Variables!.SelectMany(member => member.Variables ?? []).Should().Contain(member => member.Incomplete).And.OnlyContain(member => member.Variables == null);
		host.ReceivedEvents.OfType<OutputEvent>().Should().Contain(output => output.Output == "myInt=4\n");

		// Nothing the snapshot left behind is in the way
		host.WithScopesRequest(host.GetTopStackFrame(stop.ThreadId!.Value).Id, out var scopes).WithVariablesRequest(scopes.Scopes[0].VariablesReference, out var locals);
		locals.Should().Contain(local => local.Name == "myInt" && local.Value == "4");
	}

	[Fact]
	public async Task ASnapshot_DoesNotEnumerateASequence()
	{
		var (host, adapter, debuggee) = TestHelper.GetRunningDebugProtocolHost(testOutputHelper, startSuspended: true);
		using var _ = adapter;
		using var __ = new ProcessKiller(debuggee);
		using var ___ = host;
		await host.WithInitializeRequest().WithAttachRequest(debuggee.Id).WaitForInitializedEvent();
		host.WithBreakpointsRequest(Path.JoinFromGitRoot("tests", "DebuggableConsoleApp", "SnapshotClass.cs"), [new SharpDbgBreakpointRequest(10, Snapshot: true), new SharpDbgBreakpointRequest(11)])
			.WithConfigurationDoneRequest()
			.WithOptionalResumeRuntime(debuggee.Id, true);

		var stop = await host.WaitForStoppedEvent();
		var results = host.ReceivedEvents.OfType<SnapshotTakenEvent>().Should().ContainSingle().Subject
			.Variables.Single(variable => variable.Name == "numbers").Variables!.Single(member => member.Name == "Results");
		(results.Variables, results.Incomplete).Should().Be((null, true));
		host.WithScopesRequest(host.GetTopStackFrame(stop.ThreadId!.Value).Id, out var scopes).WithVariablesRequest(scopes.Scopes[0].VariablesReference, out var locals);
		locals.Single(local => local.Name == "before").Value.Should().Be("0", "nothing has enumerated the numbers");
	}
}
