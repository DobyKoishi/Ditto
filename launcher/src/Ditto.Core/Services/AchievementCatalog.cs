namespace Ditto.Core.Services;

public enum AchievementTier
{
    Bronze,
    Silver,
    Gold,
    Mythic
}

public sealed record AchievementCatalogEntry(
    int Id,
    string TitleEn,
    string TitleZh,
    string DescriptionEn,
    string DescriptionZh,
    int Gamerscore,
    AchievementTier Tier,
    int MaxValue,
    bool Hidden)
{
    public string GetTitle(bool isZh) => isZh ? TitleZh : TitleEn;
    public string GetDescription(bool isZh) => isZh ? DescriptionZh : DescriptionEn;
}

/// <summary>
/// Clean-room 55-entry bilingual catalog matching LMB's achievement denominators
/// (IDs 1..54 totaling 1000G + synthetic 1000 Mythic completionist award).
/// </summary>
public static class AchievementCatalog
{
    public const int BaseCount = 54;
    public const int PlatinumId = 1000;
    public const int TotalGamerscore = 1000;

    public static readonly IReadOnlyList<AchievementCatalogEntry> All =
    [
        new(1, "Keys Arrival", "初抵群岛", "Complete the opening story sequence in Leonida.", "完成雷奥尼达开篇主线剧情。", 10, AchievementTier.Bronze, 1, true),
        new(2, "Fresh Out of Parole", "重获自由", "Reunite and establish a foothold on the coast.", "重聚并在海岸线站稳脚跟。", 10, AchievementTier.Bronze, 1, true),
        new(3, "First Score", "第一票", "Pull off your first major job together.", "合作完成第一场大型行动。", 10, AchievementTier.Bronze, 1, true),
        new(4, "Vice Lights", "罪城霓虹", "Reach the Vice City chapter of the story.", "抵达罪恶都市主线章节。", 10, AchievementTier.Bronze, 1, true),
        new(5, "Low Tide, High Stakes", "低潮豪赌", "Finish the Grassrivers story arc.", "完成草河区域主线章节。", 15, AchievementTier.Bronze, 1, true),
        new(6, "Port Authority", "港口风云", "Complete the Port Gellhorn story chapter.", "完成盖尔霍恩港主线章节。", 15, AchievementTier.Bronze, 1, true),
        new(7, "Into the Hills", "深入山丘", "Complete the Mount Kalaga story chapter.", "完成卡拉加山主线章节。", 15, AchievementTier.Bronze, 1, true),
        new(8, "Neon Fallout", "霓虹余波", "Survive the mid-story turning point.", "度过主线中段的重大转折。", 15, AchievementTier.Bronze, 1, true),
        new(9, "All Bets In", "全盘押注", "Complete the penultimate heist setup.", "完成最终劫案前的关键筹备。", 15, AchievementTier.Bronze, 1, true),
        new(10, "Heat Wave", "全面通缉", "Escape the state-wide crackdown.", "在全州范围的搜捕中成功脱身。", 15, AchievementTier.Bronze, 1, true),
        new(11, "Point of No Return", "破釜沉舟", "Lock in your plan for the final job.", "敲定最终行动的完整计划。", 15, AchievementTier.Bronze, 1, true),
        new(12, "Sunset Over Vice", "罪城落日", "Complete the main story finale.", "完成主线最终章剧情。", 100, AchievementTier.Gold, 1, true),
        new(13, "State Champion", "全境制霸", "Reach 100% total game completion across Leonida.", "在雷奥尼达达成 100% 游戏完成度。", 100, AchievementTier.Gold, 100, false),
        new(14, "Daredevil Circuit", "特技巡回", "Complete all 250 stunt challenges across the state.", "完成全境 250 项特技挑战。", 40, AchievementTier.Silver, 250, false),
        new(15, "Jack of All Trades", "全能玩家", "Try all 9 distinct recreation and side activity types.", "体验全部 9 类休闲与支线活动。", 15, AchievementTier.Bronze, 9, false),
        new(16, "Deadeye Discipline", "神枪手", "Clear all 42 shooting range drills.", "通过全部 42 项靶场训练。", 15, AchievementTier.Bronze, 42, false),
        new(17, "Airspace Ace", "空域王牌", "Win all 14 drone race courses.", "赢得全部 14 场无人机竞速。", 15, AchievementTier.Bronze, 14, false),
        new(18, "Street Legend", "街头传奇", "Finish first in 20 sanctioned street and off-road races.", "在 20 场街头及越野赛事中夺冠。", 15, AchievementTier.Bronze, 20, false),
        new(19, "Clean Getaway", "完美脱身", "Lose a maximum-level police pursuit.", "摆脱最高通缉等级的警方追捕。", 10, AchievementTier.Bronze, 1, false),
        new(20, "Two-Lane Drift", "双道漂移", "Hold a clean continuous drift at high speed.", "在高速行驶中保持稳定连续漂移。", 10, AchievementTier.Bronze, 1, false),
        new(21, "Full Throttle", "油门到底", "Reach top speed in a tuned performance car.", "驾驶改装跑车达到极速。", 10, AchievementTier.Bronze, 1, false),
        new(22, "Coastal Flyer", "海岸掠影", "Pilot an aircraft cleanly under key bridges.", "驾驶飞行器安全穿越标志性大桥下方。", 10, AchievementTier.Bronze, 1, false),
        new(23, "Deep Water", "深海探秘", "Explore the reefs and wrecks off the Leonida Keys.", "探索雷奥尼达群岛外海的礁石与沉船。", 10, AchievementTier.Bronze, 1, false),
        new(24, "Local Legends", "乡野奇闻", "Complete all 8 stranger storylines across Leonida.", "完成全部 8 条陌生人支线故事。", 40, AchievementTier.Silver, 8, false),
        new(25, "Good Samaritan", "热心市民", "Step in to resolve a roadside world encounter.", "介入并解决一次路边随机事件。", 10, AchievementTier.Bronze, 1, false),
        new(26, "Night Owl", "夜猫子", "Visit a club and take in a full late-night set.", "前往俱乐部体验完整深夜演出。", 10, AchievementTier.Bronze, 1, false),
        new(27, "Inner Calm", "心静如水", "Discover and complete all 18 meditation spots.", "发现并完成全部 18 处冥想点。", 15, AchievementTier.Bronze, 18, false),
        new(28, "Picture Perfect", "完美构图", "Capture and save a scenic shot with Photo Studio.", "使用拍照模式拍摄并保存一张风景照。", 10, AchievementTier.Bronze, 1, false),
        new(29, "Full Deck", "全套珍藏", "Assemble all 3 collectible card sets.", "集齐全部 3 套收藏卡牌。", 15, AchievementTier.Bronze, 3, false),
        new(30, "Checked In Everywhere", "全城打卡", "Log in at all 100 social check-in landmarks.", "在全部 100 个地标完成打卡。", 40, AchievementTier.Silver, 100, false),
        new(31, "Challenge Accepted", "迎难而上", "Complete 50 gameplay and mastery challenges.", "完成 50 项玩法与精通挑战。", 40, AchievementTier.Silver, 50, false),
        new(32, "Custom Ride", "专属座驾", "Fully upgrade a personal vehicle at a mod shop.", "在改装店全面升级一辆个人载具。", 10, AchievementTier.Bronze, 1, false),
        new(33, "Fresh Fit", "焕然一新", "Assemble a custom outfit across every apparel slot.", "搭配一套覆盖全部服饰槽位的自定义造型。", 10, AchievementTier.Bronze, 1, false),
        new(34, "Motorhead", "车迷狂热", "Drive 100 unique vehicle models across Leonida.", "驾驶 100 种不同型号的载具。", 15, AchievementTier.Bronze, 100, false),
        new(35, "Open Water", "破浪前行", "Cross the channel on a personal watercraft.", "骑乘摩托艇横渡海峡。", 10, AchievementTier.Bronze, 1, false),
        new(36, "Swamp Runner", "沼泽飞驰", "Navigate the wetlands at speed in an airboat.", "驾驶气垫船高速穿过湿地。", 10, AchievementTier.Bronze, 1, false),
        new(37, "Backcountry Tracker", "荒野追踪", "Observe rare wildlife in the northern wilds.", "在北部荒野观察稀有野生动物。", 10, AchievementTier.Bronze, 1, false),
        new(38, "Silent Approach", "潜行大师", "Clear an enemy compound without tripping an alarm.", "不触发警报清空一处敌方据点。", 10, AchievementTier.Bronze, 1, false),
        new(39, "Vault Cracker", "金库撬手", "Crack all 5 regional bank vaults.", "破解全部 5 处区域银行金库。", 15, AchievementTier.Bronze, 5, false),
        new(40, "High Roller", "一掷千金", "Win a big payout at a local wagering venue.", "在当地娱乐场赢得大额彩金。", 10, AchievementTier.Bronze, 1, false),
        new(41, "Cartographer", "地图测绘", "Reveal all 52 map regions across Leonida.", "探索揭开全部 52 个地图区域。", 40, AchievementTier.Silver, 52, false),
        new(42, "Turf Cleared", "清扫地盘", "Shut down all 9 rival gang operations.", "捣毁全部 9 处敌对帮派据点。", 40, AchievementTier.Silver, 9, false),
        new(43, "Partner Sync", "默契配合", "Execute a seamless dual-character takedown.", "完成一次双主角协同制敌。", 10, AchievementTier.Bronze, 1, false),
        new(44, "Bounty Hunter", "赏金猎人", "Bring in a high-value bail target alive.", "活捉一名高价值悬赏目标。", 10, AchievementTier.Bronze, 1, false),
        new(45, "Off the Grid", "消失无踪", "Evade search helicopters from the wilderness.", "在荒野中成功摆脱搜捕直升机。", 10, AchievementTier.Bronze, 1, true),
        new(46, "Urban Legend", "都市传说", "Uncover a hidden Leonida urban myth encounter.", "发现一处隐藏的都市传说随机事件。", 10, AchievementTier.Bronze, 1, true),
        new(47, "Crossroads", "十字路口", "Reach 500 cumulative world reputation choices.", "累计完成 500 次世界声望抉择。", 20, AchievementTier.Bronze, 500, false),
        new(48, "Air Support", "空中支援", "Land a helicopter on a downtown skyscraper pad.", "将直升机降落在市中心摩天楼停机坪。", 10, AchievementTier.Bronze, 1, false),
        new(49, "Precision Driver", "精准车手", "Finish a timed point-to-point run with zero collisions.", "零碰撞完成一次限时点对点竞速。", 10, AchievementTier.Bronze, 1, false),
        new(50, "Arsenal Ready", "全副武装", "Customize a full loadout with optics and grips.", "为整套武器配齐瞄具与握把改装。", 10, AchievementTier.Bronze, 1, false),
        new(51, "Dirty Money", "黑金涌动", "Collect 250,000 in marked bills.", "收集 250,000 标记钞票。", 15, AchievementTier.Bronze, 250_000, false),
        new(52, "Big Spender", "挥金如土", "Spend 100,000 across shops and services.", "在商店与各类服务中消费 100,000。", 15, AchievementTier.Bronze, 100_000, false),
        new(53, "Real Estate Mogul", "地产大亨", "Acquire all 8 purchasable garages.", "购入全部 8 处可购买车库。", 15, AchievementTier.Bronze, 8, false),
        new(54, "Leonida Royalty", "雷奥尼达传奇", "Reach maximum loyalty with key contacts.", "与核心联系人达成最高信任度。", 15, AchievementTier.Bronze, 1, false),
        new(1000, "Vice Legend", "罪城传说", "Unlock all 54 base achievements.", "解锁全部 54 项基础成就。", 0, AchievementTier.Mythic, 54, false)
    ];
}
