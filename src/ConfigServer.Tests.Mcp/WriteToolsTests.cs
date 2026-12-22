using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace ConfigServer.Tests.Mcp;

[TestClass]
public class WriteToolsTests
{
    private static readonly Func<ElicitRequestParams, ElicitResult> Accept = _ => new ElicitResult
    {
        Action = "accept",
        Content = new Dictionary<string, JsonElement> { ["confirm"] = JsonDocument.Parse("true").RootElement.Clone() },
    };

    private static readonly Func<ElicitRequestParams, ElicitResult> Decline = _ => new ElicitResult { Action = "decline" };

    private static object[] Set(string key, object value, string scope = "dev") => [new { key, scope, value }];

    private static string DevFile(McpHarness h) => File.ReadAllText(Path.Combine(h.Dir, "web", "dev.json"));

    private static async Task<string> Plan(McpHarness h, object changes)
    {
        var r = await h.Call("plan_override_changes", new { app = "web", changes });
        Assert.IsTrue(r.IsError != true, McpHarness.Text(r));
        return (string)McpHarness.Data(r)["planId"]!;
    }

    [TestMethod]
    public async Task Write_tools_exist_only_for_a_write_key_and_without_the_opt_out()
    {
        await using var reader = await McpHarness.StartAsync(permission: "read");
        await using var writer = await McpHarness.StartAsync(permission: "write");
        await using var optedOut = await McpHarness.StartAsync(permission: "write", readOnlyOptOut: true);

        var Names = async (McpHarness h) => (await h.Client.ListToolsAsync()).Select(t => t.Name).ToList();
        CollectionAssert.DoesNotContain(await Names(reader), "plan_override_changes");
        CollectionAssert.Contains(await Names(writer), "plan_override_changes");
        CollectionAssert.Contains(await Names(writer), "apply_override_changes");
        CollectionAssert.DoesNotContain(await Names(optedOut), "apply_override_changes");
        Assert.AreEqual(true, (bool)McpHarness.Data(await writer.Call("whoami"))["writeEnabled"]!);
        var tools = await writer.Client.ListToolsAsync();
        Assert.AreEqual(true, tools.Single(t => t.Name == "plan_override_changes").ProtocolTool.Annotations?.ReadOnlyHint);
        var apply = tools.Single(t => t.Name == "apply_override_changes").ProtocolTool.Annotations;
        Assert.AreEqual(false, apply?.ReadOnlyHint);
        Assert.AreEqual(false, apply?.DestructiveHint);
    }

    [TestMethod]
    public async Task Plan_changes_nothing_and_shows_before_and_after()
    {
        await using var h = await McpHarness.StartAsync(permission: "write", elicit: Accept);
        var before = DevFile(h);

        var r = await h.Call("plan_override_changes", new { app = "web", changes = Set("db.host", "new-host") });

        Assert.IsTrue(r.IsError != true, McpHarness.Text(r));
        var data = McpHarness.Data(r);
        StringAssert.StartsWith((string)data["planId"]!, "plan_");
        StringAssert.Contains(data["summary"]!.AsArray()[0]!.ToString(), "\"dev-h\" -> \"new-host\"");
        Assert.AreEqual("dev.json", (string)data["files"]![0]!["name"]!);
        Assert.AreEqual(before, DevFile(h));
    }

    [TestMethod]
    public async Task Apply_after_confirmation_writes_once_and_asks_with_the_summary()
    {
        await using var h = await McpHarness.StartAsync(permission: "write", elicit: Accept);
        var id = await Plan(h, Set("db.host", "new-host"));

        var applied = await h.Call("apply_override_changes", new { planId = id });

        Assert.IsTrue(applied.IsError != true, McpHarness.Text(applied));
        StringAssert.Contains(DevFile(h), "new-host");
        Assert.AreEqual(1, h.ElicitRequests.Count);
        StringAssert.Contains(h.ElicitRequests[0].Message, "db.host");
        var again = await h.Call("apply_override_changes", new { planId = id });
        Assert.IsTrue(again.IsError);
        StringAssert.Contains(McpHarness.Text(again), "Unknown or expired");
    }

    [TestMethod]
    public async Task Declined_confirmation_writes_nothing_and_the_plan_stays_usable()
    {
        var answers = new Queue<Func<ElicitRequestParams, ElicitResult>>([Decline, Accept]);
        await using var h = await McpHarness.StartAsync(permission: "write", elicit: r => answers.Dequeue()(r));
        var before = DevFile(h);
        var id = await Plan(h, Set("db.host", "new-host"));

        var declined = await h.Call("apply_override_changes", new { planId = id });
        Assert.IsTrue(declined.IsError);
        Assert.AreEqual(before, DevFile(h));

        var accepted = await h.Call("apply_override_changes", new { planId = id });
        Assert.IsTrue(accepted.IsError != true, McpHarness.Text(accepted));
        StringAssert.Contains(DevFile(h), "new-host");
    }

    [TestMethod]
    public async Task Client_without_elicitation_cannot_apply_unless_the_operator_opted_out()
    {
        await using var strict = await McpHarness.StartAsync(permission: "write");
        var before = DevFile(strict);
        var id = await Plan(strict, Set("db.host", "new-host"));
        var refused = await strict.Call("apply_override_changes", new { planId = id });
        Assert.IsTrue(refused.IsError);
        StringAssert.Contains(McpHarness.Text(refused), "cannot ask");
        Assert.AreEqual(before, DevFile(strict));

        await using var lenient = await McpHarness.StartAsync(permission: "write", noConfirm: true);
        var id2 = await Plan(lenient, Set("db.host", "new-host"));
        Assert.IsTrue((await lenient.Call("apply_override_changes", new { planId = id2 })).IsError != true);
        StringAssert.Contains(DevFile(lenient), "new-host");
    }

    [TestMethod]
    public async Task A_change_made_after_the_plan_gives_a_conflict_and_writes_nothing()
    {
        await using var h = await McpHarness.StartAsync(permission: "write", elicit: Accept);
        var id = await Plan(h, Set("db.host", "new-host"));
        File.WriteAllText(Path.Combine(h.Dir, "web", "dev.json"), "{\"debug\":false,\"db\":{\"host\":\"someone-else\"}}");

        var applied = await h.Call("apply_override_changes", new { planId = id });

        Assert.IsTrue(applied.IsError);
        StringAssert.Contains(McpHarness.Text(applied), "changed since the plan");
        StringAssert.Contains(DevFile(h), "someone-else");
        Assert.IsFalse(DevFile(h).Contains("new-host"));
    }

    [TestMethod]
    [DataRow("db.password")]
    [DataRow("vendor.blob")]
    [DataRow("some.apiKey")]
    public async Task Secret_keys_cannot_be_set_through_the_server(string key)
    {
        await using var h = await McpHarness.StartAsync(permission: "write", elicit: Accept);

        var r = await h.Call("plan_override_changes", new { app = "web", changes = Set(key, "x") });

        Assert.IsTrue(r.IsError);
        StringAssert.Contains(McpHarness.Text(r), "secret");
    }

    [TestMethod]
    public async Task The_key_scope_decides_which_scopes_can_be_planned()
    {
        await using var h = await McpHarness.StartAsync(apps: ["web"], environments: ["dev"], permission: "write");

        var prod = await h.Call("plan_override_changes", new { app = "web", changes = Set("db.host", "x", "prod") });
        var def = await h.Call("plan_override_changes", new { app = "web", changes = Set("debug", true, "default") });
        var dev = await h.Call("plan_override_changes", new { app = "web", changes = Set("debug", false, "dev") });

        Assert.IsTrue(prod.IsError); StringAssert.Contains(McpHarness.Text(prod), "403");
        Assert.IsTrue(def.IsError); StringAssert.Contains(McpHarness.Text(def), "403");
        Assert.IsTrue(dev.IsError != true, McpHarness.Text(dev));
    }

    [TestMethod]
    public async Task A_key_with_every_environment_can_change_the_default_scope()
    {
        await using var h = await McpHarness.StartAsync(apps: ["web"], permission: "write", elicit: Accept);
        var id = await Plan(h, Set("debug", true, "default"));

        Assert.IsTrue((await h.Call("apply_override_changes", new { planId = id })).IsError != true);

        StringAssert.Contains(File.ReadAllText(Path.Combine(h.Dir, "web", "default.json")), "true");
    }

    [TestMethod]
    public async Task Remove_and_input_limits()
    {
        await using var h = await McpHarness.StartAsync(permission: "write", elicit: Accept);

        var id = await Plan(h, new[] { new { key = "note", scope = "dev", remove = true } });
        Assert.IsTrue((await h.Call("apply_override_changes", new { planId = id })).IsError != true);
        Assert.IsFalse(DevFile(h).Contains("\"note\""));

        var tooMany = Enumerable.Range(0, 21).Select(i => new { key = "k" + i, scope = "dev", value = i }).ToArray();
        Assert.IsTrue((await h.Call("plan_override_changes", new { app = "web", changes = tooMany })).IsError);
        var dup = new[] { new { key = "a", scope = "dev", value = 1 }, new { key = "a", scope = "dev", value = 2 } };
        Assert.IsTrue((await h.Call("plan_override_changes", new { app = "web", changes = dup })).IsError);
        Assert.IsTrue((await h.Call("plan_override_changes", new { app = "web", changes = Set("o", new { a = 1 }) })).IsError);
        Assert.IsTrue((await h.Call("plan_override_changes", new { app = "web", changes = Array.Empty<object>() })).IsError);
        Assert.IsTrue((await h.Call("apply_override_changes", new { planId = "plan_nope" })).IsError);
    }

    [TestMethod]
    public void Plan_store_expires_plans_and_binds_them_to_a_session()
    {
        var clock = new FakeTime();
        var store = new ConfigServer.Mcp.PlanStore(clock);
        var plan = store.Add("web", "etag", [], "s", "session-1");

        Assert.IsNull(store.Take(plan.Id, "session-2"));
        clock.Now += ConfigServer.Mcp.PlanStore.Lifetime + TimeSpan.FromSeconds(1);
        Assert.IsNull(store.Take(plan.Id, "session-1"));
    }

    private sealed class FakeTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 22, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
