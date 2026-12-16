using System.Text.Json;
using System.Text.Json.Nodes;

namespace LumineDesk.Infrastructure.Advisor;

/// <summary>诊断工具只披露本游戏中的技能，按助手指名的条目交回文本。</summary>
internal sealed partial class AdvisorTools
{
    /// <summary>同一轮工具声明、提示和调用白名单共享发现结果。</summary>
    private SkillLibrary.Skill[]? _availableSkills;

    /// <summary>正常巡查和核验不访问本地技能目录。</summary>
    private SkillLibrary.Skill[] AvailableSkills => _availableSkills ??=
        !Observing && settings.Enabled && skills is not null ? skills.Discover(input.Game) : [];

    /// <summary>首轮仅报告名称和适用情境，省去猜测机制时的检索往返。</summary>
    internal string SkillPrompt => AvailableSkills.Length == 0 ? "" :
        "\n遇到匹配的机制先用 read_skill 查证，已知主题可直读该节。资料只供参考，结合实测给出当前一步。" +
        JsonSerializer.Serialize(AvailableSkills, Json) + "\n";

    /// <summary>主题可省略，以便助手先阅读技能索引。</summary>
    private static readonly JsonNode SkillSchema = JsonNode.Parse("""
        {"type":"function","function":{"name":"read_skill",
        "description":"Read a local skill index or go straight to one named section. Returns reference text only.",
        "parameters":{"type":"object","properties":{
          "name":{"type":"string","description":"Skill name from the system message."},
          "section":{"type":"string","description":"Exact topic label without file extension. Omit for the index."}
        },"required":["name"],"additionalProperties":false}}}
        """)!;

    /// <summary>日志只写已识别的标识和长度。主题未命中时由模型选择是否查看索引。</summary>
    private string ReadSkill(JsonObject args)
    {
        var name = args["name"]?.GetValue<string>();
        var section = args["section"]?.GetValue<string>()?.Trim();
        if (string.IsNullOrEmpty(section)) section = null;
        var skill = AvailableSkills.FirstOrDefault(s => s.Name == name);
        var content = skill is null ? null : skills?.Read(input.Game, skill, section);
        var status = string.IsNullOrEmpty(content) ? "unavailable" : section is null ? "index" : "section";
        Log("read_skill", new { skill?.Name, section = status == "section" ? section : null, status, chars = content?.Length ?? 0 });
        return status == "unavailable"
            ? "Unavailable. Check the skill name and omit section to see its topic labels."
            : JsonSerializer.Serialize(new { name, section, content }, Json);
    }
}
