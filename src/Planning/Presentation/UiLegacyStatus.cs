using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace CoopSolver;

internal static partial class Ui
{
    // The inputs of this table remain stable for old cache files and old hosts.
    private static readonly Dictionary<string,string> legacyStatuses=new(StringComparer.Ordinal)
    {
        ["进入战斗时捕获第一回合；中途可切换跟随实战。"]="status.001",
        ["按本场第一回合计算，实战操作不会改写开局结果。"]="status.002",
        ["结算后自动跟随当前盘面。"]="status.003",
        ["实战偏离原路线 · 下方旧路线仅供对照，正在重算"]="status.004",
        ["余线与现盘不符 · 下方仅供对照，正在重算"]="status.005",
        ["正在重算 · 上一盘面路线"]="status.006",
        ["已复算可继续执行的步骤"]="status.007",
        ["已复核可继续执行的步骤"]="status.007",
        ["盘面匹配，复核余线"]="status.008",
        ["动作匹配，复核余线"]="status.009",
        ["正在从现盘试接余线"]="status.010",
        ["计算已暂停"]="status.011",
        ["手动暂停"]="status.012",
        ["开始搜索"]="status.013",
        ["暂停搜索"]="status.014",
        ["暂停计算"]="status.015",
        ["继续计算"]="status.016",
        ["开始求解"]="status.017",
        ["正在优化胜线"]="status.018",
        ["等待实战结算"]="status.019",
        ["等待房主共享"]="status.020",
        ["正在计算当前盘面"]="status.021",
        ["当前盘面已复算"]="status.022",
        ["当前盘面已复核"]="status.022",
        ["核对实战盘面"]="status.023",
        ["正在评估当前选牌"]="status.024",
        ["已保留开局路线"]="status.025",
        ["已保留路线"]="status.026",
        ["等待求解"]="status.027",
        ["等待实战盘面"]="status.028",
        ["等待战斗开局"]="status.029",
        ["从战斗开局计算"]="status.030",
        ["已续用缓存"]="status.031",
        ["正在接续搜索"]="status.032",
        ["开局路线供对照"]="status.033",
        ["下方保留上一次路线，结算后核对已执行的步骤。"]="status.034",
        ["正在结算实战动作"]="status.035",
        ["当前选牌"]="status.036",
        ["正在计算"]="status.037",
        ["计算中"]="status.038",
        ["开局搜索出错："]="status.039",
        ["实战搜索出错："]="status.040",
        ["自动打牌已停止："]="status.041",
        ["原生搜索启动失败，请查看游戏日志"]="notice.mod_start",
        ["原生试算与当前战斗不一致，已停止推荐"]="notice.mod_stopped",
        ["原生试算无法恢复本场操作记录，请重新载入战斗"]="notice.mod_restart",
        ["实战偏离原路线"]="ui.058",
        ["选牌已变化"]="notice.pick_changed",
        ["当前盘面没有已核实的路线"]="extra.no_verified",
        ["当前推荐无法按原战损和用药继续"]="notice.play_cost",
        ["需要使用计划外的药水"]="notice.play_potion",
        ["动作或路线复核超时"]="notice.play_timeout",
        ["检测到其他操作"]="status.042",
        ["扣血超过起始路线"]="status.043",
        ["无法核实当前局面"]="status.044",
        ["无法复算起始路线"]="status.045",
        ["无法复核起始路线"]="status.045",
        ["当前局面无法沿原损失路线继续"]="status.046",
        ["动作未完成"]="status.047",
        ["选牌未完成"]="status.048",
        ["无法核对当前选择"]="status.049",
        ["意外的选牌"]="status.049",
        ["选牌与路线不符"]="status.050",
        ["药水槽已变化"]="status.051",
        ["目标已变化"]="status.052",
        ["手牌已变化"]="status.053",
        ["当前盘面搜索出错："]="status.054",
        ["模组规则无法模拟："]="status.055",
        ["盘面与模拟不一致："]="status.056",
        ["未覆盖的效果："]="status.057",
        ["开局路线读取失败："]="status.058",
        ["开局结果仅保留在内存："]="status.059",
        ["实战续线未写入："]="status.060",
        ["实战路径未写入："]="status.061",
        ["共享路线过大"]="status.062",
        ["路线中有敌方招式按攻击意图结算。"]="status.063",
        ["部分战斗效果的实机结算仍待核对。"]="status.064",
        ["（按攻击意图结算）"]="status.066",
        ["搜索因内存回收不足而停滞"]="status.067",
        ["核对中"]="extra.checking",
        ["等待搜索"]="extra.waiting_search",
        ["主机已关闭广播"]="extra.host_disabled",
        ["已验证队友动作的换序 · 正在核对盘面"]="extra.reordered_verified",
        ["正在核对选牌后的余线"]="extra.checking_after_choice",
        ["提前结束回合，正在复核余线"]="extra.early_end",
        ["提前结束回合 · 正在复核余线"]="extra.early_end",
        ["本机旧路线未清除："]="extra.old_routes_not_removed",
        ["本机路线读取失败："]="notice.routes_read_failed",
        ["本机路线未写入："]="notice.routes_save_failed",
        ["本机权重未写入："]="notice.weights_not_saved",
        ["模拟胜利"]="extra.sim_win",
        ["全队倒下"]="extra.party_down",
        ["完整路线 · 全队倒下"]="extra.complete_loss",
        ["胜负未定"]="extra.undecided",
        ["当前盘面没有已核实的路线"]="extra.no_verified",
        ["动作执行前战斗已结束"]="extra.combat_ended",
        ["达到验证预算"]="extra.validation_budget",
        ["原路线未通过复算："]="extra.original_replay_failed",
        ["原路线未通过复核："]="extra.original_replay_failed",
        ["动作进度组合超出验证范围"]="extra.progress_combinations",
        ["达到换序验证预算"]="extra.reorder_budget",
        ["已验证，箭头简化达到预算"]="extra.simplify_budget",
        ["换序后缺少可比较的盘面"]="extra.reorder_state_missing",
        ["同一进度的盘面不同"]="extra.same_progress_diff",
        ["重排后的段末与原路线不同"]="extra.reorder_end_diff",
        ["无法恢复该回合起点："]="extra.restore_round_failed",
        ["没有找到与这条路线对应的模拟盘面"]="extra.missing_sim_state",
        ["路线缺少该回合的动作"]="extra.missing_round_actions",
        ["无法复算原行动顺序"]="extra.original_order_failed",
        ["无法复核原行动顺序"]="extra.original_order_failed",
        ["盘面已变化，请重新求解。"]="extra.state_changed_restart",
        ["候选路线未能从原盘面复算到胜利。"]="extra.candidate_win_failed",
        ["候选路线未能从原盘面复核到胜利。"]="extra.candidate_win_failed",
        ["本次搜索未找到完整胜线。"]="extra.no_complete_win",
        ["已到搜索时间上限。"]="extra.time_limit",
        ["发现时搜索量未记录"]="extra.found_unrecorded",
        ["供对照"]="extra.reference",
        ["待复算"]="extra.pending_verify",
        ["待复核"]="extra.pending_verify",
        ["发现时"]="extra.found_at",
        ["胜后复活，余 1 血"]="extra.victory_revive_one",
        ["胜后复活"]="extra.victory_revive_one",
        ["搜索中"]="status.037",
        ["正在搜索当前盘面"]="status.021",
        ["等待主机路线"]="status.020",
        ["盘面计算出错："]="status.054",
        ["开局计算出错："]="status.039",
        ["实战计算出错："]="status.040"
    };
    private static readonly Regex legacyStatusPattern=new(
        @"已执行 (?<played>\d+) 步|提前执行第 (?<early>\d+) 步|累计模拟 (?<visits>[\d.kMB]+) 次|"+
        string.Join("|",legacyStatuses.Keys.OrderByDescending(value=>value.Length).Select(Regex.Escape)),RegexOptions.Compiled);
    private static readonly Regex legacyGraphError=new(@"^第(?<round>\d+)回合(?<status>(?:路线图|分列图)生成失败|仅支持原顺序)：(?<reason>.*)$",
        RegexOptions.Compiled|RegexOptions.Singleline);
    private static readonly Regex graphStepFailure=new(
        @"^(?:原路线未通过复[算核]|无法恢复该回合起点)：#(?<step>\d+) P(?<seat>\d+) (?<move>.+?)(?:，| · )(?<cause>.*)$",
        RegexOptions.Compiled|RegexOptions.Singleline);
    private static readonly Regex graphEffectState=new(
        @"facts-unavailable:(?<cause>missing-captured-power-state|unqualified-internal-power-state|unqualified-field):(?<type>[\w.]+)",
        RegexOptions.Compiled);

    internal static bool IsRouteVerificationNotice(string raw)
    {
        int separator=raw.IndexOf('：');
        return raw.AsSpan().TrimStart().StartsWith("compact:replay:",StringComparison.Ordinal) ||
            separator>=0 && raw.AsSpan(separator+1).TrimStart().StartsWith("compact:replay:",StringComparison.Ordinal);
    }

    internal static bool IsInformation(string raw)=>
        IsRouteVerificationNotice(raw) ||
        raw is "计算已暂停" or "手动暂停" or "搜索因内存回收不足而停滞" or
            "主机已关闭广播" or "提前结束回合，正在复核余线" or "提前结束回合 · 正在复核余线" or
            "已验证队友动作的换序 · 正在核对盘面" or "正在核对选牌后的余线" or
            "自动打牌已停止：检测到其他操作" or "自动打牌已停止：实战偏离原路线";

    internal static string Warning(string raw)
    {
        const string legacyHoverSuffix="悬停查看详情。";
        if(raw.EndsWith(legacyHoverSuffix,StringComparison.Ordinal))
            raw=raw[..^legacyHoverSuffix.Length].TrimEnd();
        if(raw=="内存已达到搜索上限，计算暂停。")return "";
        if(IsRouteVerificationNotice(raw))return Text("compact.error.replay");
        if(raw.StartsWith("compact:",StringComparison.Ordinal))return Text("compact.error.title",CompactWarning(raw));
        if(legacyStatuses.TryGetValue(raw,out var exact))return WarningTitle(Text(exact));
        var graph=legacyGraphError.Match(raw);
        if(graph.Success)
        {
            if(graph.Groups["status"].Value=="仅支持原顺序")return "";
            string rawReason=graph.Groups["reason"].Value.Trim();
            const string missingEndpoint="原路线终点缺少可比较的盘面";
            if(rawReason.StartsWith(missingEndpoint,StringComparison.Ordinal))
                rawReason=rawReason[missingEndpoint.Length..].Trim().TrimStart('·','，','：',':').TrimStart();
            var step=graphStepFailure.Match(rawReason);
            string rawCause=step.Success?step.Groups["cause"].Value.Trim():rawReason;
            if(rawCause is "无法复算原行动顺序" or "无法复核原行动顺序")rawCause="";
            string? cause=GraphFailureReason(rawCause);
            string label=cause??Text("notice.graph_unknown_cause");
            if(step.Success)
            {
                string move=step.Groups["move"].Value;
                string? name=move=="结束回合"?Text("route.end_turn"):
                    MegaCrit.Sts2.Core.Localization.LocString.GetIfExists("cards",move+".title")?.GetFormattedText()??
                    MegaCrit.Sts2.Core.Localization.LocString.GetIfExists("potions",move+".title")?.GetFormattedText();
                label=Text("notice.graph_step",step.Groups["step"].Value,step.Groups["seat"].Value,
                    CaptionSuffix("P"+step.Groups["seat"].Value,name??""),label);
            }
            return Text("extra.round_graph_error",graph.Groups["round"].Value,label);
        }
        int separator=raw.IndexOf('：');
        if(separator>=0 && legacyStatuses.TryGetValue(raw[..(separator+1)],out var keyForPrefix))
        {
            string details=raw[(separator+1)..].Trim();
            if(details.StartsWith("compact:",StringComparison.Ordinal))
                return Text("compact.error.title",CompactWarning(details));
            if(legacyStatuses.TryGetValue(details,out var reason))
                return Text(keyForPrefix)+Text(reason);
            if(keyForPrefix=="status.055")
            {
                string[] mod=details.Split(" · ",2,StringSplitOptions.None);
                return Text(keyForPrefix)+mod[0];
            }
            if(keyForPrefix=="status.057" && RouteEffectName(details) is {} effect)
                return Text(keyForPrefix)+effect;
            return WarningTitle(Text(keyForPrefix));
        }
        return WarningPunctuation(Status(raw));
    }

    private static readonly Regex compactEnemyCapacity=new(
        @"\bEnemy count (?<count>[0-9]+) exceeds (?:HotLimits\.MaxEnemies \()?(?<limit>[0-9]+)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static string CompactWarning(string details)
    {
        var parts=details.Split(':',3);
        if(parts.Length!=3)return Text("compact.error.position");
        string kind=parts[1], detail=parts[2];
        if(kind=="worker")return Text("compact.error.worker");
        if(kind=="enemy_hp")
        {
            var values=detail.Split('|',2)[0].Split(':',2);
            if(values.Length==2 && int.TryParse(values[0],out int expected) && int.TryParse(values[1],out int actual))
                return Text("compact.error.enemy_hp",expected,actual);
            return Text("compact.error.replay");
        }
        if(kind=="capacity")
        {
            var match=compactEnemyCapacity.Match(detail);
            if(match.Success)
                return Text("compact.error.enemy_limit",match.Groups["count"].Value,match.Groups["limit"].Value);
        }

        string? subject=null;
        if(kind is "effect" or "action")
        {
            subject=kind=="effect"?RouteEffectName(detail):null;
            string source=detail.Split(" / ",2,StringSplitOptions.None)[0];
            int typeEnd=source.IndexOf(": ",StringComparison.Ordinal);
            if(typeEnd>0)source=source[(typeEnd+2)..];
            int prefix=source.IndexOf('.');
            if(subject==null && ModelEntry(prefix<0?source:source[(prefix+1)..]) is {} entry)
            {
                foreach(string table in new[]{"cards","potions","powers","relics"})
                    if((subject=EffectTitle(table,entry+".title"))!=null)break;
            }
        }
        if(kind is not ("effect" or "action" or "capacity" or "position"))
            return WarningTitle(Text("status.054"));
        string caption=Text("compact.error."+kind);
        return subject==null?caption:caption+CaptionSeparator+subject;
    }

    private static string? RouteEffectName(string details)
    {
        const string enemyMove="enemy-move-unmodeled:";
        if(details.StartsWith(enemyMove,StringComparison.Ordinal))
        {
            string enemy=details[enemyMove.Length..].Split('/',2)[0];
            return EffectTitle("monsters",enemy+".name")??ModelEntry(enemy);
        }
        int hook=details.IndexOf('.');
        if(hook<=0 || details.IndexOf(':',hook)<0 || ModelEntry(details[..hook]) is not {} entry)
            return null;
        foreach(string table in new[]{"powers","cards","potions","relics","afflictions","orbs","enchantments","modifiers"})
            if(EffectTitle(table,entry+".title") is {} name)return name;
        return EffectTitle("monsters",entry+".name")??entry;
    }

    private static string? EffectTitle(string table,string key)=>
        MegaCrit.Sts2.Core.Localization.LocString.GetIfExists(table,key)?.GetFormattedText() is {Length:>0} name?name:null;

    private static string? ModelEntry(string value)=>
        value.Length>0 && value.All(c=>char.IsAsciiLetterOrDigit(c) || c=='_')?value:null;

    private static string? GraphFailureReason(string raw)
    {
        string? key=raw switch
        {
            "手牌身份变化" or "planned-card-not-found"=>"notice.graph_card_missing",
            "卡牌目标变化" or "药水目标变化" or "invalid-target" or "potion-target-invalid"=>"notice.graph_target_invalid",
            "玩家行动状态变化" or "行动者已变化" or "owner-ended" or "already-ended"=>"notice.graph_player_unavailable",
            "unplayable"=>"notice.graph_card_unplayable",
            "药水槽变化" or "generated-potion-slot-changed" or "potion-not-captured"=>"notice.graph_potion_missing",
            "选牌菜单或选择已变化" or "选牌在原牌堆中的位置已变化" or "药水选牌变化" or "选牌步骤消失"=>"status.050",
            "回合编号与记录不同"=>"notice.graph_round_changed",
            _=>legacyStatuses.GetValueOrDefault(raw)
        };
        if(key!=null)return Text(key);
        var match=graphEffectState.Match(raw);
        if(!match.Success || match.Length!=raw.Length)return null;
        string type=match.Groups["type"].Value.Split('.')[^1];
        string cause=match.Groups["cause"].Value;
        if(cause=="unqualified-field")return Text("notice.graph_unknown_cause");
        var power=MegaCrit.Sts2.Core.Models.ModelDb.All.OfType<MegaCrit.Sts2.Core.Models.PowerModel>()
            .FirstOrDefault(model=>model.GetType().Name==type);
        key=cause=="missing-captured-power-state"?"notice.graph_power_state_missing":"notice.graph_power_state_unverified";
        return power?.Title.GetFormattedText() is {Length:>0} name?Text(key,name):Text("notice.graph_unknown_cause");
    }

    private static string WarningPunctuation(string text)=>text.Replace(" · ",CaptionSeparator,StringComparison.Ordinal);
    private static string CaptionSeparator=>Language switch
    {
        "zhs" or "zht" or "jpn"=>"：",
        "fra"=>" : ",
        _=>": "
    };

    private static string WarningTitle(string text)=>text.TrimEnd().TrimEnd(':','：').TrimEnd();

    // Match against the original string. Translated text is never parsed again.
    private static string Status(string raw)=>
        legacyStatusPattern.Replace(raw,match=>
        {
            var played=match.Groups["played"];
            var early=match.Groups["early"];
            var visits=match.Groups["visits"];
            if(played.Success)return Text("format.034",played.Value);
            if(early.Success)return Text("format.035",early.Value);
            return visits.Success?Text("format.036",visits.Value):Text(legacyStatuses[match.Value]);
        });
}
