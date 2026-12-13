using System.IO;
using System.Text.Json.Nodes;
using LumineDesk.App.Composition;
using LumineDesk.App.Services;
using LumineDesk.Infrastructure.Storage;
using LumineDesk.Platform.Windows.Security;
using Microsoft.Extensions.Logging.Abstractions;

namespace LumineDesk.App.Tests;

/// <summary>在独立的用户目录中模拟外部编辑和关窗时的保存。</summary>
public sealed class SettingsServiceTests : IDisposable
{
    /// <summary>每个用例使用独立目录，避免访问真实配置。</summary>
    private readonly AppPaths _paths = new(Path.Combine(Path.GetTempPath(), $"lumine-settings-{Guid.NewGuid():N}"));

    /// <summary>创建与应用相同的设置存储。</summary>
    private SettingsStore CreateStore() =>
        new(_paths.SettingsFile, new DpapiSecretProtector(), NullLogger<SettingsStore>.Instance);

    /// <summary>模拟打开客户端，首次启动会生成配置文件。</summary>
    private SettingsService Open() => new(CreateStore(), NullLogger<SettingsService>.Instance, _paths);

    /// <summary>无本地修改时，即使请求了保存也应原样保留外部文件。</summary>
    [Fact]
    public void Flush_NoLocalChangesLeavesExternalFileUntouched()
    {
        var settings = Open();
        Assert.True(File.Exists(_paths.SettingsFile));
        const string external = "{ /* external */ \"max_steps\": 42, \"future_option\": true, }";
        File.WriteAllText(_paths.SettingsFile, external);
        settings.Current.Debug.SimulateGame = true;
        settings.RequestSave();
        settings.Flush();

        Assert.Equal(external, File.ReadAllText(_paths.SettingsFile));
        Assert.Equal(42, Open().Current.MaxSteps);
    }

    /// <summary>同一配置组的不同字段可以分别修改，后续保存不能回写旧快照。</summary>
    [Fact]
    public void Flush_MergesNestedChangesAcrossSavesAndRestart()
    {
        var settings = Open();
        settings.Current.Capture.JpegQuality = 72;
        settings.Flush();
        var external = JsonNode.Parse(File.ReadAllText(_paths.SettingsFile))!;
        external["capture"]!["jpeg_quality"] = 84;
        external["capture"]!["future_option"] = "keep";
        File.WriteAllText(_paths.SettingsFile, external.ToJsonString());

        settings.Current.Capture.FrameSize = "1920x1080";
        settings.Flush();
        settings.Current.MaxSteps = 23;
        settings.Flush();
        settings.Flush();

        var saved = Open().Current;
        Assert.Equal(84, saved.Capture.JpegQuality);
        Assert.Equal("1920x1080", saved.Capture.FrameSize);
        Assert.Equal(23, saved.MaxSteps);
        var document = JsonNode.Parse(File.ReadAllText(_paths.SettingsFile))!;
        Assert.Equal("keep", document["capture"]!["future_option"]!.GetValue<string>());
    }

    /// <summary>助手密钥与主密钥分别保护，自动保存保留未编辑的外部设置。</summary>
    [Fact]
    public void Supervisor_PersistsProtectedIndependentCredentials()
    {
        var settings = Open();
        settings.Current.ModelServer.ApiKey = "primary-example";
        settings.Current.Supervisor.ApiKey = "assistant-example";
        settings.Current.Supervisor.Enabled = true;
        settings.Flush();
        var file = File.ReadAllText(_paths.SettingsFile);
        Assert.DoesNotContain("primary-example", file);
        Assert.DoesNotContain("assistant-example", file);
        var saved = Open().Current;
        Assert.Equal("primary-example", saved.ModelServer.ApiKey);
        Assert.Equal("assistant-example", saved.Supervisor.ApiKey);
        Assert.True(saved.Supervisor.Enabled);
    }

    /// <summary>同一字段两端都有修改时使用本次界面输入，已保存的输入不再覆盖之后的外部修改。</summary>
    [Fact]
    public void Flush_OnlyPendingEditsWinConflicts()
    {
        var settings = Open();
        var store = CreateStore();
        var external = store.Load();
        external.MaxSteps = 42;
        store.Save(external);
        settings.Current.MaxSteps = 17;
        settings.Flush();
        Assert.Equal(17, store.Load().MaxSteps);

        store.Save(external);
        settings.Current.Language = "en-US";
        settings.Flush();
        Assert.Equal(42, store.Load().MaxSteps);
    }

    /// <summary>保留外部密文，允许界面更换或清空密钥，避免将密文再次加密。</summary>
    [Fact]
    public void Flush_PreservesExternalKeyAndProtectsLocalReplacement()
    {
        var settings = Open();
        var store = CreateStore();
        var external = store.Load();
        external.ModelServer.ApiKey = "external-example";
        store.Save(external);
        var cipher = JsonNode.Parse(File.ReadAllText(_paths.SettingsFile))!["model_server"]!["api_key"]!.GetValue<string>();
        settings.Current.ModelServer.TimeoutSeconds = 30;
        settings.Flush();
        Assert.Contains(cipher, File.ReadAllText(_paths.SettingsFile));
        Assert.Equal("external-example", store.Load().ModelServer.ApiKey);

        settings.Current.ModelServer.ApiKey = "protected:local-example";
        settings.Flush();
        Assert.DoesNotContain("local-example", File.ReadAllText(_paths.SettingsFile));
        Assert.Equal("protected:local-example", store.Load().ModelServer.ApiKey);
        settings.Current.ModelServer.ApiKey = null;
        settings.Flush();
        Assert.Null(store.Load().ModelServer.ApiKey);
    }

    /// <summary>字典的新增和删除按键合并，数组按整项替换。</summary>
    [Fact]
    public void Flush_MergesDictionaryEditsAndReplacesLists()
    {
        var settings = Open();
        var store = CreateStore();
        var removed = settings.Current.Games.Keys.First();
        var external = store.Load();
        external.Games["external"] = new() { Instruction = "保留" };
        store.Save(external);
        settings.Current.Games.Remove(removed);
        settings.Current.Games["local"] = new() { Instruction = "新增" };
        settings.Current.DefaultHandoffReleaseKeys = ["W"];
        settings.Flush();

        var saved = store.Load();
        Assert.False(saved.Games.ContainsKey(removed));
        Assert.Equal("保留", saved.Games["external"].Instruction);
        Assert.Equal("新增", saved.Games["local"].Instruction);
        Assert.Equal(["W"], saved.DefaultHandoffReleaseKeys);
    }

    /// <summary>外部文件写到一半时不覆盖，修复后可以重试尚未保存的修改。</summary>
    [Fact]
    public void Flush_RetriesAfterIncompleteExternalEdit()
    {
        var settings = Open();
        settings.Current.MaxSteps = 12;
        File.WriteAllText(_paths.SettingsFile, "{");
        settings.Flush();
        Assert.Equal("{", File.ReadAllText(_paths.SettingsFile));
        File.WriteAllText(_paths.SettingsFile, """{"capture":{"jpeg_quality":84}}""");
        settings.Flush();

        var saved = Open().Current;
        Assert.Equal(12, saved.MaxSteps);
        Assert.Equal(84, saved.Capture.JpegQuality);
    }

    /// <summary>精简配置未列出游戏时，修改一条指令仍保留其他内置设置。</summary>
    [Fact]
    public void Flush_UsesImplicitProfilesWhenGamesIsOmitted()
    {
        Directory.CreateDirectory(_paths.UserDirectory);
        File.WriteAllText(_paths.SettingsFile, "{}");
        var settings = Open();
        var game = settings.Current.Games.Keys.First();
        settings.Current.Games[game].Instruction = "新任务";
        settings.Flush();

        var saved = Open().Current;
        Assert.Equal(settings.Current.Games.Count, saved.Games.Count);
        Assert.Equal(settings.Current.Games[game].ProcessName, saved.Games[game].ProcessName);
        Assert.Equal("新任务", saved.Games[game].Instruction);
    }

    /// <summary>损坏文件备份后，用户从外部恢复的配置不应在退出时又被默认值覆盖。</summary>
    [Fact]
    public void Flush_PreservesExternalRepairAfterStartupRecovery()
    {
        Directory.CreateDirectory(_paths.UserDirectory);
        File.WriteAllText(_paths.SettingsFile, "{");
        var settings = Open();
        Assert.Equal("{", File.ReadAllText(_paths.SettingsFile + ".broken"));
        Assert.Equal(0, CreateStore().Load().MaxSteps);
        File.WriteAllText(_paths.SettingsFile, """{"max_steps":42}""");

        settings.Flush();
        Assert.Equal(42, Open().Current.MaxSteps);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Directory.Exists(_paths.BaseDirectory))
        {
            Directory.Delete(_paths.BaseDirectory, recursive: true);
        }
    }
}
