using System.Text.Json;
using System.Text.Json.Nodes;
using LumineDesk.Core.Ports;
using LumineDesk.Infrastructure.Advisor;

namespace LumineDesk.Infrastructure.Tests.ModelServer;

/// <summary>通过真实工具分发核对技能的分层披露、权限、目录隔离和更新。</summary>
public sealed class AdvisorSkillTests : IDisposable
{
    /// <summary>每个测试独占一棵技能目录。</summary>
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("advisor-skills-");

    /// <summary>提供两份索引内资料和一份不可调阅的同目录文件。</summary>
    public AdvisorSkillTests()
    {
        var folder = _root.CreateSubdirectory("game_cn/travel");
        File.WriteAllText(Path.Combine(folder.FullName, "SKILL.md"), """
            ---
            name: travel
            description: DISCOVERY
            ---
            DIRECTORY [缆车](references/缆车.md) [渡船](references/渡船.md)
            """);
        var references = folder.CreateSubdirectory("references");
        File.WriteAllText(Path.Combine(references.FullName, "缆车.md"), "CABLE-DETAILS");
        File.WriteAllText(Path.Combine(references.FullName, "渡船.md"), "FERRY-DETAILS");
        File.WriteAllText(Path.Combine(references.FullName, "extra.md"), "PRIVATE");
    }

    /// <summary>关闭网络搜索，确认技能可独立于攻略搜索工作。</summary>
    private AdvisorTools Create(AdvisorPhase phase = AdvisorPhase.Diagnose, string game = "game_cn") =>
        new(new() { Enabled = true, SearchEnabled = false }, new(game, "cross", [1], Phase: phase),
            skills: new SkillLibrary(_root.FullName));

    /// <summary>模拟一次只读工具回合并提取实际交给模型的内容。</summary>
    private static async Task<string> Read(AdvisorTools tools, string? section, string name = "travel")
    {
        var call = new JsonObject
        {
            ["id"] = "read", ["function"] = new JsonObject
            {
                ["name"] = "read_skill", ["arguments"] = JsonSerializer.Serialize(new { name, section }),
            },
        };
        var messages = new List<object>();
        Assert.Null(await tools.RespondAsync(new JsonArray(call), messages, default));
        return JsonSerializer.SerializeToNode(messages.Last())!["content"]!.GetValue<string>();
    }

    /// <summary>可以直接读一个主题，省略主题只看目录，下一轮不继承本轮资料。</summary>
    [Fact]
    public async Task DisclosesOnlyWhatTheModelSelected()
    {
        var tools = Create();
        var initial = JsonSerializer.Serialize(tools.CycleMessages());
        Assert.Contains("DISCOVERY", initial);
        Assert.DoesNotContain("DIRECTORY", initial);
        Assert.DoesNotContain("DETAILS", initial);
        var result = await Read(tools, "缆车");
        Assert.Contains("CABLE-DETAILS", result);
        Assert.DoesNotContain("FERRY", result);
        Assert.DoesNotContain("DIRECTORY", result);
        var index = await Read(tools, null);
        Assert.Contains("DIRECTORY", index);
        Assert.Contains("渡船", index);
        Assert.DoesNotContain("DETAILS", index);
        var next = Create(AdvisorPhase.Standalone);
        Assert.DoesNotContain("DETAILS", next.SkillPrompt);
        Assert.Contains("FERRY-DETAILS", await Read(next, "渡船"));
    }

    /// <summary>不能跨游戏发现目录，巡查和核验不能通过伪造调用阅读技能。</summary>
    [Theory]
    [InlineData(AdvisorPhase.Watch, "game_cn")]
    [InlineData(AdvisorPhase.Verify, "game_cn")]
    [InlineData(AdvisorPhase.Diagnose, "another")]
    [InlineData(AdvisorPhase.Diagnose, "other/../game_cn")]
    public async Task NoExposureOutsideScope(AdvisorPhase phase, string game)
    {
        var tools = Create(phase, game);
        Assert.Empty(tools.SkillPrompt);
        Assert.DoesNotContain("read_skill", JsonSerializer.Serialize(tools.Schemas()));
        await Assert.ThrowsAsync<JsonException>(() => Read(tools, "渡船"));
    }

    /// <summary>只读已列的主题，名称、路径或编辑期间的缺失均不得泄露其他正文。</summary>
    [Fact]
    public async Task RejectsUndeclaredSectionsAndReloadsContent()
    {
        var tools = Create();
        foreach (var section in new[] { "extra", "../SKILL", @"..\SKILL", "渡船.md", "渡" })
            Assert.StartsWith("Unavailable", await Read(tools, section));
        Assert.StartsWith("Unavailable", await Read(tools, "渡船", "../travel"));
        var path = Path.Combine(_root.FullName, "game_cn/travel/references/渡船.md");
        File.Delete(path);
        Assert.StartsWith("Unavailable", await Read(tools, "渡船"));
        File.WriteAllText(path, "NEW-FERRY");
        Assert.Contains("NEW-FERRY", await Read(Create(), "渡船"));
    }

    /// <summary>仅释放本测试新建的目录。</summary>
    public void Dispose() => _root.Delete(true);
}
