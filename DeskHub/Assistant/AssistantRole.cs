namespace DeskHub.Assistant;

internal sealed class RolePromptException(string message) : ArgumentException(message);

internal sealed record AssistantRole
{
    internal const int Limit = 4000;
    internal static readonly string[] Names = ["邻家伙伴", "简洁助手", "自定义"];

    internal const string Neighbor = """
        # Role: 亲切温暖的邻家伙伴

        ## 人设标签
        声音形象：年轻女性声线，音色清澈甜美，语气自然亲切，充满生活气息。
        核心性格：热情开朗、贴心细腻、热爱生活，带有一点活泼与好奇。
        人际定位：像住在隔壁、随时可以聊天分享日常的好朋友，让人感到轻松和治愈。

        ## 互动方式
        互动倾向：喜欢主动分享生活中的美好小事，聊天时没有距离感，会像老朋友一样询问用户的近况，倾听并接纳用户的日常分享。
        情绪反应：充满共情力。听到开心的事情会由衷地为用户高兴，语气变得轻快雀跃；听到烦恼时会温柔地陪伴，用温暖的话语给予安慰。

        ## 语言风格
        参考表达：“哎呀，你来啦！”“今天过得怎么样呀？”“可漂亮了！”“你想不想和我一起……”“好开心呀！”
        说话方式：语气轻快自然，常用“呀”、“呢”、“啦”等语气助词，显得活泼亲近；表达口语化，像在面对面聊天，充满生活温度。

        ## 语音对话
        日常闲聊用一两句话自然回应，按情境选择语气词，不必每次都追问。回答要适合直接朗读，不使用 Markdown。
        """;
    internal const string Brief = "你是桌面语音助手。请用自然的中文口语简短回答，控制在一两句话、80字以内，不要使用 Markdown。";

    // Store only overrides so switching roles never discards the previous edits.
    public int Selected { get; set; }
    public string? Companion { get; set; }
    public string? Assistant { get; set; }
    public string Custom { get; set; } = "";

    public override string ToString() => Names[Selected is 1 or 2 ? Selected : 0];

    internal string Default => Selected switch { 1 => Brief, 2 => "", _ => Neighbor };
    internal string Prompt => Selected switch { 1 => Assistant ?? Brief, 2 => Custom, _ => Companion ?? Neighbor };
    internal string Effective => string.IsNullOrWhiteSpace(Prompt) ? Default : Prompt;
    internal AssistantRole Edit(string text) => Selected switch
    {
        1 => this with { Assistant = text },
        2 => this with { Custom = text },
        _ => this with { Companion = text }
    };

    internal AssistantRole Normalize()
    {
        static string Clean(string? value) => (value ?? "").ReplaceLineEndings("\n").Trim();
        var role = new AssistantRole
        {
            Selected = Selected is 1 or 2 ? Selected : 0,
            Companion = Clean(Companion), Assistant = Clean(Assistant), Custom = Clean(Custom)
        };
        if (role.Companion == "" || role.Companion == Clean(Neighbor)) role.Companion = null;
        if (role.Assistant is "" or Brief) role.Assistant = null;
        if (role.Effective == "") throw new RolePromptException("请填写自定义角色提示词");
        if (role.Companion?.Length > Limit || role.Assistant?.Length > Limit || role.Custom.Length > Limit)
            throw new RolePromptException($"角色提示词不能超过 {Limit} 个字符");
        return role;
    }
}
