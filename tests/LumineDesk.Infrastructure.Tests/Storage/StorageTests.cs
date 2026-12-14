using System.Text;
using LumineDesk.Core.Configuration;
using LumineDesk.Core.Ports;
using LumineDesk.Infrastructure.Storage;
using Microsoft.Extensions.Logging.Abstractions;

namespace LumineDesk.Infrastructure.Tests.Storage;

/// <summary>提示词与设置的存储。</summary>
public sealed class StorageTests : IDisposable
{
    /// <summary>临时目录。</summary>
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "lumine-tests-" + Guid.NewGuid().ToString("N"));

    /// <summary>反转字符串的假加密器。</summary>
    private sealed class ReverseProtector : ISecretProtector
    {
        /// <inheritdoc />
        public string Protect(string plainText) => new(plainText.Reverse().ToArray());

        /// <inheritdoc />
        public string Unprotect(string protectedText) => new(protectedText.Reverse().ToArray());
    }

    /// <summary>创建带内置提示词的存储。</summary>
    private PromptRepository CreatePrompts()
    {
        var builtIn = Path.Combine(_directory, "prompts");
        Directory.CreateDirectory(Path.Combine(builtIn, "games"));
        Directory.CreateDirectory(Path.Combine(builtIn, "modes"));
        File.WriteAllText(Path.Combine(builtIn, "games", "genshin_impact_cn.txt"), "原神正文", new UTF8Encoding(true));
        File.WriteAllText(Path.Combine(builtIn, "modes", "instant.txt"), "结尾 <instruction>");
        return new PromptRepository(builtIn, Path.Combine(_directory, "User", "prompts"));
    }

    /// <summary>默认读取内置提示词（去掉 BOM）；保存后读取覆盖版本；恢复默认后删除覆盖。</summary>
    [Fact]
    public void Prompts_OverrideAndRestore()
    {
        var prompts = CreatePrompts();
        Assert.Equal("原神正文", prompts.GetGamePrompt("genshin_impact_cn"));
        Assert.False(prompts.IsCustomized("genshin_impact_cn"));

        prompts.SaveGamePrompt("genshin_impact_cn", "自定义");
        Assert.True(prompts.IsCustomized("genshin_impact_cn"));
        Assert.Equal("自定义", prompts.GetGamePrompt("genshin_impact_cn"));
        Assert.Equal("原神正文", prompts.GetDefaultGamePrompt("genshin_impact_cn"));

        prompts.SaveGamePrompt("my_game", "新游戏");
        Assert.Equal(["genshin_impact_cn", "my_game"], prompts.ListGames());
        Assert.Null(prompts.GetDefaultGamePrompt("my_game"));

        prompts.RestoreDefault("genshin_impact_cn");
        Assert.Equal("原神正文", prompts.GetGamePrompt("genshin_impact_cn"));
        Assert.Equal("结尾 <instruction>", prompts.GetModeEnding(ModelMode.Instant, "genshin_impact_cn"));
        Assert.Throws<FileNotFoundException>(() => prompts.GetModeEnding(ModelMode.Reasoning, "x"));
        Assert.Throws<KeyNotFoundException>(() => prompts.GetGamePrompt("unknown"));
    }

    /// <summary>游戏名不能包含路径字符。</summary>
    [Theory]
    [InlineData("../x")]
    [InlineData("a/b")]
    [InlineData("..")]
    [InlineData("")]
    public void Prompts_RejectPathNames(string game)
    {
        Assert.Throws<ArgumentException>(() => CreatePrompts().SaveGamePrompt(game, "x"));
    }

    /// <summary>设置往返保存：snake_case，API Key 加密写入、读取时解密。</summary>
    [Fact]
    public void Settings_RoundTrip()
    {
        var path = Path.Combine(_directory, "User", "settings.json");
        var store = new SettingsStore(path, new ReverseProtector(), NullLogger<SettingsStore>.Instance);
        Assert.Equal("http://localhost:8000", store.Load().ModelServer.ApiUrl);

        var settings = new AppSettings { MaxSteps = 9, SelectedGame = "genshin_impact_cn", ExecutionDataMaxMb = 1536 };
        settings.ModelServer.ApiKey = "sk-123";
        settings.Capture.Mode = CaptureMode.BitBlt;
        settings.Capture.JpegQuality = 72;
        settings.Debug.MockModelServer = true;
        settings.Debug.SimulateGame = true;
        store.Save(settings);

        var text = File.ReadAllText(path);
        Assert.Contains("\"max_steps\": 9", text);
        Assert.Contains("\"execution_data_max_mb\": 1536", text);
        Assert.Contains("\"bit_blt\"", text);
        Assert.Contains("\"jpeg_quality\": 72", text);
        Assert.Contains("protected:321-ks", text);
        Assert.DoesNotContain("sk-123", text);
        Assert.DoesNotContain("\"debug\"", text);

        var loaded = store.Load();
        Assert.Equal(9, loaded.MaxSteps);
        Assert.Equal(1536, loaded.ExecutionDataMaxMb);
        Assert.Equal("sk-123", loaded.ModelServer.ApiKey);
        Assert.Equal(CaptureMode.BitBlt, loaded.Capture.Mode);
        Assert.Equal(72, loaded.Capture.JpegQuality);
        Assert.Equal(settings.Games.Keys.Order(), loaded.Games.Keys.Order());

        // 调试选项默认关闭且不保存；旧版本文件中的调试选项也不读取。
        Assert.False(loaded.Debug.MockModelServer || loaded.Debug.MockReasoning || loaded.Debug.SimulateGame);
        File.WriteAllText(path, text.Replace("\"max_steps\": 9", "\"max_steps\": 9, \"debug\": { \"mock_model_server\": true, \"simulate_game\": true }"));
        loaded = store.Load();
        Assert.Equal(9, loaded.MaxSteps);
        Assert.False(loaded.Debug.MockModelServer || loaded.Debug.SimulateGame);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, "*.tmp"));
    }

    /// <summary>保留旧版的自建搜索服务和助手模型，升级后自动选择对应模式。</summary>
    [Theory]
    [InlineData("exa", "Auto")]
    [InlineData("native", "Auto")]
    [InlineData("sear_xng", "Custom")]
    [InlineData("free_research", "FreeResearch")]
    public void SearchModeMigrationPreservesOtherSettings(string old, string expected)
    {
        Directory.CreateDirectory(_directory);
        var file = Path.Combine(_directory, "settings.json");
        File.WriteAllText(file, $$$"""{"supervisor":{"model":"vision","provider":"{{{old}}}","search_url":"https://custom.example/search"}}""");
        var store = new SettingsStore(file, new ReverseProtector(), Microsoft.Extensions.Logging.Abstractions.NullLogger<SettingsStore>.Instance);
        var config = store.Load().Supervisor;
        Assert.Equal("vision", config.Model);
        Assert.Equal("https://custom.example/search", config.SearchUrl);
        Assert.Equal(expected, config.Provider.ToString());
    }

    /// <summary>记忆按目标隔离并跨实例恢复，取消后不能覆盖旧记录。</summary>
    [Fact]
    public void TaskMemoryAppendsUpdatesAndIsolatesTasks()
    {
        var memory = new TaskMemory(_directory);
        var notes = Enumerable.Range(1, 20).Select(i => new ProgressNote(i.ToString(), "screen", "plan",
            "", "", "unknown", "progress")).ToArray();
        for (var i = 0; i < notes.Length; i++) memory.Append("game/goal", i + 1, notes[i], default);
        notes[1] = notes[1] with { Outcome = "success" };
        memory.Append("game/goal", 2, notes[1], default);
        Assert.Throws<OperationCanceledException>(() => memory.Append("game/goal", 21, notes[0], new CancellationToken(true)));
        var restarted = new TaskMemory(_directory);
        Assert.Empty(restarted.Load("new goal"));
        Assert.Equal(notes, restarted.Load("game/goal"));
        Assert.Single(Directory.GetFiles(_directory));
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }
}
