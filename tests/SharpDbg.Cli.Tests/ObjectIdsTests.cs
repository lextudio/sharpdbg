using AwesomeAssertions;
using AwesomeAssertions.Execution;
using SharpDbg.Application.Protocol;
using SharpDbg.Cli.Tests.Helpers;
using SharpDbg.DapProtocol;

namespace SharpDbg.Cli.Tests;

public class ObjectIdsTests(ITestOutputHelper testOutputHelper)
{
	private static readonly string SourceFile = Path.JoinFromGitRoot("tests", "DebuggableConsoleApp", "ObjectIdsClass.cs");
	private const int CreatedLine = 29;
	private const int ElsewhereLine = 41;

	[Fact]
	public async Task AnObjectId_NamesTheObjectWhereNoVariableDoes()
	{
		var (host, adapter, debuggee) = TestHelper.GetRunningDebugProtocolHost(testOutputHelper, startSuspended: true);
		using var _ = adapter;
		using var __ = new ProcessKiller(debuggee);
		using var ___ = host;
		await host.WithInitializeRequest().WithAttachRequest(debuggee.Id).WaitForInitializedEvent();
		host.WithBreakpointsRequest([CreatedLine, ElsewhereLine], SourceFile).WithConfigurationDoneRequest().WithOptionalResumeRuntime(debuggee.Id, true);
		using var assertionScope = new AssertionScope();

		var stop = await host.WaitForStoppedEvent();
		stop.ReadStopInfo().line.Should().Be(CreatedLine);
		var threadId = stop.ThreadId!.Value;
		var variables = Locals(host, threadId);
		Create(host, variables["head"]).Should().Be("$1");
		Create(host, variables["numbers"]).Should().Be("$2");
		// The same object, reached another way, keeps its name
		var frameId = host.GetTopStackFrame(threadId).Id;
		Create(host, host.Evaluate(frameId, "head.Next").VariablesReference).Should().Be("$3");
		Create(host, variables["tail"]).Should().Be("$3");
		var ofValueType = host.SendRequest(new CreateObjectIdArguments { VariablesReference = host.Evaluate(frameId, "date").VariablesReference });
		(ofValueType is DapError).Should().BeTrue("a value has no identity");

		variables = Locals(host, threadId, values => values["head"].Should().EndWith(" {$1}"));
		host.Evaluate(frameId, "ReferenceEquals($1.Next, tail) && $2.Length == 3").Result.Should().Be("true");
		host.SendRequestSync(new DeleteObjectIdArguments { VariablesReference = variables["tail"] }).Name.Should().Be("$3");
		host.SendRequestSync(new DeleteObjectIdArguments { VariablesReference = variables["tail"] }).Name.Should().BeNull();
		host.Evaluate(frameId, "$3").Result.Should().StartWith("error:");
		host.Evaluate(frameId, "head").Result.Should().EndWith(" {$1}");

		await Continue(host, threadId);
		host.GetTopStackFrame(threadId).Name.Should().Contain("Elsewhere");
		frameId = host.GetTopStackFrame(threadId).Id;
		// Twice: an evaluation must not use the name up
		for (var i = 0; i < 2; i++)
		{
			var named = host.Evaluate(frameId, "$1");
			named.Result.Should().EndWith(" {$1}");
			host.WithVariablesRequest(named.VariablesReference, out var members);
			members.Should().Contain(member => member.Name == "Name" && member.Value == "\"head\"");
		}
		host.Evaluate(frameId, "$2[1] + value").Result.Should().Be("5");

		// The name does not keep the object alive
		await Continue(host, threadId);
		host.Evaluate(host.GetTopStackFrame(threadId).Id, "$1").Result.Should().StartWith("error:");
	}

	private static async Task Continue(DebugProtocolHost host, int threadId)
	{
		host.SendRequestSync(new ContinueArguments { ThreadId = threadId });
		(await host.WaitForStoppedEvent()).ReadStopInfo().line.Should().Be(ElsewhereLine);
	}

	private static string? Create(DebugProtocolHost host, int variablesReference) =>
		host.SendRequestSync(new CreateObjectIdArguments { VariablesReference = variablesReference }).Name;

	private static Dictionary<string, int> Locals(DebugProtocolHost host, int threadId, Action<Dictionary<string, string>>? inspectValues = null)
	{
		host.WithScopesRequest(host.GetTopStackFrame(threadId).Id, out var scopes);
		host.WithVariablesRequest(scopes.Scopes[0].VariablesReference, out var variables);
		inspectValues?.Invoke(variables.ToDictionary(variable => variable.Name, variable => variable.Value));
		return variables.ToDictionary(variable => variable.Name, variable => variable.VariablesReference);
	}
}
