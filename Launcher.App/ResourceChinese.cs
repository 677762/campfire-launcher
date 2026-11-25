namespace Campfire;

internal static class ResourceChinese
{
    internal sealed record Entry(string Slug, string SearchTitle, string Name, string Summary, params string[] Aliases);
    private static readonly Entry[] Entries =
    [
        new("all-the-mods-9", "All the Mods 9", "全模组 9", "以科技、魔法和探索为主的大型整合包，包含任务与后期合成目标。", "全模组9", "全模组九", "ATM9"),
        new("all-the-mods-10", "All the Mods 10", "全模组 10", "全模组系列的新版整合包，围绕自动化、魔法、探索及任务进度展开。", "全模组10", "ATM10"),
        new("all-the-mods-9-to-the-sky", "All the Mods 9 To the Sky", "全模组 9 空岛版", "从一座空岛开始，通过科技、魔法和任务获取资源。", "ATM9空岛", "全模组9空岛"),
        new("all-the-mods-9-no-frills", "All the Mods 9 No Frills", "全模组 9 轻量版", "精简了部分扩展内容的全模组 9，适合偏好较小模组规模的玩家。", "ATM9轻量"),
        new("better-mc-forge-bmc4", "Better MC", "更好的我的世界 · Forge", "保留原版玩法，扩展地形、生物、建筑与探索内容。", "更好的我的世界", "更好的MC", "BMC4"),
        new("better-mc-fabric-bmc2", "Better MC", "更好的我的世界 · Fabric", "使用 Fabric 的原版拓展包，包含新的地图探索和冒险内容。", "BMC2"),
        new("better-mc-neoforge-bmc5", "Better MC", "更好的我的世界 · NeoForge", "使用 NeoForge 的原版拓展包，加入更多维度、群系和建筑。", "BMC5"),
        new("fabulously-optimized", "Fabulously Optimized", "极致优化", "以提升帧率、改善画面和补充常用图形功能为主的 Fabric 整合包。", "极致优化包", "FO"),
        new("simply-optimized", "Simply Optimized", "简易优化", "精简的 Fabric 优化整合包，重点改善 Minecraft 的运行性能。"),
        new("sop", "Simply Optimized", "简易优化", "精简的 Fabric 优化整合包，重点改善 Minecraft 的运行性能。"),
        new("forgeously-optimized", "Forgeously Optimized", "Forge 优化", "面向 Forge 的性能优化包，添加常用渲染与性能模组。"),
        new("prominence-2-rpg", "Prominence II RPG", "巅峰之境 II", "包含角色成长、战斗、任务、地牢与地图探索的 RPG 整合包。", "巅峰之境2"),
        new("rlcraft", "RLCraft", "真实生存", "以挑战生存为主，增加了生存机制、怪物和冒险内容。"),
        new("cobblemon", "Cobblemon", "方块宝可梦", "在 Minecraft 中收集、培养方块风格的宝可梦，并进行对战。", "宝可梦", "方可梦"),
        new("pixelmon", "Pixelmon", "像素宝可梦", "在 Minecraft 中探索、捕捉、训练宝可梦并参与对战。"),
        new("create", "Create", "机械动力", "用齿轮、传动和机械装置建造自动化生产线与运输设施。"),
        new("journeymap", "JourneyMap", "旅行地图", "记录探索过的地图区域，提供小地图、全屏地图与路径点。"),
        new("jei", "Just Enough Items", "物品管理器 · JEI", "在物品列表中查找物品、合成配方及物品用途。", "JEI"),
        new("just-enough-items", "Just Enough Items", "物品管理器 · JEI", "在物品列表中查找物品、合成配方及物品用途。"),
        new("jade", "Jade", "玉质探针", "查看准星指向的方块和实体信息。", "玉质探针"),
        new("sodium", "Sodium", "钠", "优化游戏渲染，提升帧率并改善帧时间。", "钠模组"),
        new("lithium", "Lithium", "锂", "优化游戏逻辑，改善单人世界和服务端运行表现。"),
        new("iris", "Iris Shaders", "虹膜光影", "为 Minecraft 加载光影包，并可配合钠改善渲染性能。", "虹膜"),
        new("iris-shaders", "Iris Shaders", "虹膜光影", "为 Minecraft 加载光影包，并可配合钠改善渲染性能。"),
        new("fabric-api", "Fabric API", "Fabric 接口库", "为 Fabric 模组提供通用的游戏接口。"),
        new("ferrite-core", "FerriteCore", "铁氧体磁芯", "减少一些游戏数据结构占用的内存。"),
        new("ferritecore", "FerriteCore", "铁氧体磁芯", "减少一些游戏数据结构占用的内存。"),
        new("modmenu", "Mod Menu", "模组菜单", "在游戏中查看模组列表和部分模组的配置入口。")
    ];

    internal static Entry? Find(MarketProject item)
    {
        string slug = Normalize(item.Slug);
        return Entries.FirstOrDefault(entry => Normalize(entry.Slug) == slug);
    }

    internal static string SearchText(string query)
    {
        string input = Normalize(query);
        if (input.Length == 0) return "";
        var entry = Entries.FirstOrDefault(item => Normalize(item.Name) == input || item.Aliases.Any(alias => Normalize(alias) == input));
        if (entry is not null) return entry.SearchTitle;
        return input switch
        {
            "优化" or "性能优化" => "optimized",
            "空岛" => "skyblock",
            "冒险" => "adventure",
            "生存" => "survival",
            "魔法" => "magic",
            "科技" => "tech",
            _ => query.Trim()
        };
    }

    private static string Normalize(string value) =>
        new(value.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
}
