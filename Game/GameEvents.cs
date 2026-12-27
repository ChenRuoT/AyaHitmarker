using System;
using EFT;
using EFT.Ballistics;
using UnityEngine;

namespace AyaHitmarker.Game;

/// <summary>
/// 游戏事件桥。
///
/// 实测（2026-10-10，EFT 1.2.0.0 一局）后确定的两个**唯一**事件源：
///
///  命中 → <c>GlobalEventDispatcher.OnBeingHit</c>  (Action&lt;DamageInfo, Player&gt;)
///          一局 61 次，每命中恰好 1 条，DidBodyDamage / DidArmorDamage 已算好。
///          其中 6 条 bodyDmg=armorDmg=0 —— 那就是**鞭尸**（打尸体），过滤掉即可。
///
///  击杀 → <c>Player.OnPlayerDeadStatic</c>  (Action&lt;Player, IPlayer, DamageInfo, EBodyPart&gt;)
///          一局 11 次，与 GlobalEventDispatcher.OnKill 同刻同数，但多带 DamageInfo 和 EBodyPart，
///          击杀播报需要的信息（部位/武器/距离）只有它有。
///
/// **以下两个源已废弃，不要再接回来：**
///  - <c>Player.ApplyShot</c>：一发子弹触发多条，且 19/104 条 dmg=0（鞭尸），时序还在死亡事件之后。
///  - <c>Player.ApplyDamageInfo</c>：只在**护甲板**路径触发（全部 collider=RibcageUp + armorDmg&gt;0），
///    且 postfix 里 DidBodyDamage 恒为 0（by-value 拷贝，方法体内的写入看不到）。
///
/// 另外 5.0 里 <c>Player.Init</c> 已不存在，旧版「补 Init 订阅每个玩家的 BeingHitAction」的路子失效。
///
/// IL2CPP 的事件在 interop 里是**真 C# event**，事件类型是托管 <c>System.Action&lt;...&gt;</c>，
/// 直接 <c>+=</c> 订阅即可（<c>add_X_Managed</c> 是事件访问器，显式调用会 CS0571）。
/// </summary>
internal static class GameEvents
{
    /// <summary>新的 raid 会话开始（主玩家已生成）。</summary>
    internal static event Action? RaidStarted;

    internal static event Action? RaidEnded;

    private static bool _staticSubscribed;
    private static IntPtr _lastDispatcher;
    private static GlobalEventDispatcher? _subscribedDispatcher;
    private static bool _inRaid;
    private static bool _hitSeenThisRaid;
    private static bool _resolveLogged;
    private static float _nextPollTime;

    // 必须持有强引用，否则委托被 GC 回收后 IL2CPP 侧就是悬空指针。
#if SPT_MONO
    private static readonly GlobalEventDispatcher.GDelegate25 OnBeingHitCb = OnGlobalBeingHit;
#else
    private static readonly Action<DamageInfo, Player> OnBeingHitCb = OnGlobalBeingHit;
#endif
    private static readonly Action<Player, IPlayer, DamageInfo, EBodyPart> OnPlayerDeadCb = OnPlayerDead;

    internal static bool DispatcherPresent => _lastDispatcher != IntPtr.Zero;

    internal static bool InRaid => _inRaid;

    /// <summary>诊断用：当前战局 / 订阅状态。</summary>
    internal static string DebugState =>
        $"inRaid={_inRaid} dispatcher=0x{_lastDispatcher.ToInt64():X}";

    /// <summary>进程内只需订阅一次（静态事件）。</summary>
    internal static void EnsureStaticSubscribed()
    {
        if (_staticSubscribed) return;
        try
        {
            Player.OnPlayerDeadStatic += OnPlayerDeadCb;
            _staticSubscribed = true;
            Plugin.Logger.LogInfo("[events] Player.OnPlayerDeadStatic 已订阅");
        }
        catch (Exception ex)
        {
            Plugin.Logger.LogError($"[events] 订阅 Player.OnPlayerDeadStatic 失败: {ex}");
        }
    }

    /// <summary>
    /// 主线程每帧调用（内部限频 4Hz）。
    ///
    /// <para>
    /// **战局边界以主玩家为准。** 实测（2026-10-19 同一进程三连局）`GlobalEventDispatcher`
    /// 的 Singleton 实例跨局**不变**（三个战局、dispatcher 指针一次都没变），
    /// 所以不能用 dispatcher 指针判局。主玩家（`GameWorld.MainPlayer.Profile`）出现 = 进图，
    /// 消失 = 回菜单 / 结算。
    /// </para>
    ///
    /// <para>
    /// **每局开局强制重绑 `OnBeingHit`。** 同一份日志里第 2、3 局玩家命中完全收不到事件
    /// （击杀正常、`SessionCounters.HitCount` 在涨，说明事件链本身是通的），只有每局重绑
    /// 才能兜住游戏在换局时清掉 / 替换 `OnBeingHit` 订阅的情况。重绑幂等（先摘再挂）。
    /// </para>
    /// </summary>
    internal static void Poll()
    {
        float now = Time.unscaledTime;
        if (now < _nextPollTime) return;
        _nextPollTime = now + 0.25f;

        PollNow();
    }

    private static void PollNow()
    {
        GlobalEventDispatcher? dispatcher = null;
        try
        {
            dispatcher = Comfort.Common.Singleton<GlobalEventDispatcher>.Instance;
        }
        catch (Exception ex)
        {
            if (!_resolveLogged)
            {
                _resolveLogged = true;
                Plugin.Logger.LogWarning($"[events] 无法解析 GlobalEventDispatcher.Instance（本局不会有命中提示）: {ex.Message}");
            }
            return;
        }

        bool inRaid = IsInRaid();
        bool raidStarted = inRaid && !_inRaid;
        bool raidEnded = !inRaid && _inRaid;
        _inRaid = inRaid;

        if (dispatcher != null)
        {
            // 实例变了（正常情况）或新的一局（兜底）都重绑一次。
#if SPT_MONO
            if (!ReferenceEquals(dispatcher, _subscribedDispatcher) || raidStarted)
#else
            if (dispatcher.Pointer != _lastDispatcher || raidStarted)
#endif
                BindOnBeingHit(dispatcher, raidStarted ? "raid started" : "dispatcher changed");
        }
        else if (_lastDispatcher != IntPtr.Zero)
        {
            _subscribedDispatcher = null;
            _lastDispatcher = IntPtr.Zero;
        }

        if (raidStarted)
        {
            _hitSeenThisRaid = false;
            Raise(RaidStarted, "raid started (main player)");
        }

        if (raidEnded) Raise(RaidEnded, "raid ended (main player gone)");
    }

    /// <summary>
    /// 每局第一发 OnBeingHit 打一行 —— 用来在日志里直接确认「这一局的命中事件到底通没通」，
    /// 不用依赖诊断日志开关（0.5.2 之后的连续战局丢订阅问题就靠这行判定）。
    /// </summary>
    private static void NoteFirstHitOfRaid(Player? victim)
    {
        if (_hitSeenThisRaid) return;
        _hitSeenThisRaid = true;
        try
        {
            Plugin.Logger.LogInfo($"[events] 本局第一发 OnBeingHit（victim={SafeNickname(victim)}，inRaid={_inRaid}）");
        }
        catch { /* ignore */ }
    }

    /// <summary>
    /// 进图判据：主玩家和档案都在。菜单 / 撤离结算界面里这两个都会消失。
    /// 不能只看 <c>GameWorld.Instance</c>：MonoBehaviour 的 interop 代理被销毁后不是 C# null。
    /// </summary>
    private static bool IsInRaid()
    {
        try
        {
            var world = Comfort.Common.Singleton<GameWorld>.Instance;
            return world != null && world.MainPlayer?.Profile != null;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>把 OnBeingHit 重绑到给定 dispatcher。幂等：先摘再挂，重复调用不会叠加。</summary>
    private static void BindOnBeingHit(GlobalEventDispatcher dispatcher, string reason)
    {
        try
        {
            if (_subscribedDispatcher != null)
            {
                try { _subscribedDispatcher.OnBeingHit -= OnBeingHitCb; } catch { /* 旧对象可能已销毁 */ }
            }

            _subscribedDispatcher = dispatcher;
            dispatcher.OnBeingHit += OnBeingHitCb;
#if SPT_MONO
            _lastDispatcher = new IntPtr(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(dispatcher));
#else
            _lastDispatcher = dispatcher.Pointer;
#endif
            Plugin.Logger.LogInfo($"[events] OnBeingHit 已绑定（{reason}，dispatcher=0x{_lastDispatcher.ToInt64():X}，inRaid={_inRaid}）");
        }
        catch (Exception ex)
        {
            _lastDispatcher = IntPtr.Zero;
            Plugin.Logger.LogError($"[events] 订阅 GlobalEventDispatcher.OnBeingHit 失败（{reason}）: {ex}");
        }
    }

    internal static void Shutdown()
    {
        if (_staticSubscribed)
        {
            try { Player.OnPlayerDeadStatic -= OnPlayerDeadCb; } catch { /* ignore */ }
            _staticSubscribed = false;
        }

        try { _subscribedDispatcher?.OnBeingHit -= OnBeingHitCb; } catch { /* ignore */ }
        _subscribedDispatcher = null;
        _lastDispatcher = IntPtr.Zero;
        _inRaid = false;

        RaidStarted = null;
        RaidEnded = null;
    }

    // ------------------------------------------------------------------ 命中

    private static void OnGlobalBeingHit(DamageInfo info, Player victim)
    {
        try
        {
            ReconProbe.NoteHitEvent();
            NoteFirstHitOfRaid(victim);

            bool victimIsLocal = victim != null && victim.IsYourPlayer;
            var aggressor = info.Player?.iPlayer;
            bool aggressorIsLocal = aggressor != null && aggressor.IsYourPlayer;

            // 探查局（路线图 S1/S2）：在过滤之前记录本地玩家参与的事件。
            // 「受害者是我」这条路径原来被下面的 !IsYourPlayer 直接丢掉，所以日志里从来没有它。
            if (Plugin.Cfg.DebugEnabled.Value && (victimIsLocal || aggressorIsLocal))
                ReconProbe.LogHit(info, victim, aggressor, victimIsLocal, aggressorIsLocal);

            float body = info.DidBodyDamage;
            float armor = info.DidArmorDamage;

            // 鞭尸（打尸体）和「完全没造成伤害」都是 0/0，直接丢。
            // 这条过滤正是旧 Mono 项目 DamagePatch.cs 里那句注释的等价物。
            if (body + armor <= 0.01f) return;

            // 0.6 e：受害者是我时也要送到主线程（受击方向指示用）。
            // 其他 bot 互相打（我既不是受害者也不是攻击者）仍然丢弃，避免无谓的队列流量。
            if (!aggressorIsLocal && !victimIsLocal) return;

            // 攻击者方位 = 弹道来源 - 命中点（取不到时用 -Direction）。只存世界向量，主线程再换算成屏幕角度。
            Vector3 incoming = info.MasterOrigin - info.HitPoint;
            if (incoming.sqrMagnitude < 0.01f) incoming = -info.Direction;

            // 爆头：不能看 info.BodyPartColliderType（子弹命中时恒为 None，见 HeadshotRules），读被打中的碰撞体
            var headSource = ReadHeadSource(info, aggressorIsLocal, out int partId, out int partColliderId, out int infoColliderId);

            // 护甲结局（挡下 / 击穿）要看有没有后续事件，事件线程上判不了 —— 主线程的 PlateStageMerger 填
            var record = new HitRecord(
                body,
                armor,
                headSource != HeadSource.None,
                victimIsLocal,
                SafeTargetKey(victim),
                info.HitPoint,
                incoming);

            if (Plugin.Cfg.DebugEnabled.Value)
            {
                // plate = 板阶段（body≈0 且 armor>0）；raw = 护甲处理后的剩余伤害；
                // blunt / blockedBy / deflectedBy 是游戏自己的标记，用来对照 ArmorHitRules 的判据（0.6.1 起 penetrated 恒为 True，已证无用）
                Plugin.Logger.LogInfo(
                    $"[hit] victim={SafeNickname(victim)} key={record.TargetKey} body={record.BodyDamage:0.##} " +
                    $"armor={record.ArmorDamage:0.##} head={record.Headshot} headSrc={headSource} " +
                    $"part={partId} partCol={partColliderId} infoCol={infoColliderId} " +
                    $"plate={ArmorHitRules.IsPlateStage(body, armor)} raw={info.Damage:0.##} " +
                    $"penetrated={info.Penetrated} blunt={info.Blunt} blockedBy={info.BlockedBy.HasValue} " +
                    $"deflectedBy={info.DeflectedBy.HasValue} pen={info.PenetrationPower:0.##} ammoArmorDmg={info.ArmorDamage:0.##} " +
                    $"type={info.DamageType} collider={info.BodyPartColliderType} point={info.HitPoint} self={victimIsLocal}");
            }

            FeedbackBus.EnqueueHit(record);
        }
        catch (Exception ex)
        {
            Plugin.Logger.LogError($"[events] OnBeingHit 处理失败: {ex}");
        }
    }

    // 本机玩家打出的子弹命中里，读到了 / 没读到被击中部位的次数（只在事件线程上改，诊断用，不需要原子）
    private static int _partReadable;
    private static int _partMissing;
    private static bool _partMissingWarned;
    private static bool _partFailureWarned;

    /// <summary>本机子弹命中累计这么多次、且一次都没读到过被击中部位，就告警一次（说明 HittedBallisticCollider 路线不通）。</summary>
    private const int PartMissingWarnThreshold = 30;

    /// <summary>
    /// <c>GlobalEventDispatcher.OnBeingHit</c> 不带 <c>EBodyPart</c>，只有 <c>DamageInfo</c>。
    /// 它自己的 <c>BodyPartColliderType</c> 在子弹命中时恒为 None（<c>BodyPartCollider.ApplyHit</c> 之后才写，事件更早），
    /// 所以改读 <c>HittedBallisticCollider</c>：<c>Shot</c> 建 <c>DamageInfo</c> 时带进来的、被打中的碰撞体，
    /// 身体命中时它就是 <c>BodyPartCollider</c>，字段 <c>BodyPartType</c> 与击杀事件里的 <c>EBodyPart</c> 是同一个枚举。
    /// 只是读托管对象的字段，不调 Unity API，事件线程上安全；任何异常都当“读不到”处理。
    /// 判定规则在纯逻辑的 <see cref="HeadshotRules"/>（可离线测）。
    /// </summary>
    private static HeadSource ReadHeadSource(
        DamageInfo info, bool aggressorIsLocal, out int bodyPart, out int ballisticCollider, out int infoCollider)
    {
        infoCollider = (int)info.BodyPartColliderType;
        bodyPart = HeadshotRules.Unavailable;
        ballisticCollider = HeadshotRules.Unavailable;

        try
        {
#if SPT_MONO
            var part = info.HittedBallisticCollider as BodyPartCollider;
#else
            var part = info.HittedBallisticCollider?.TryCast<BodyPartCollider>();
#endif
            if (part != null)
            {
                bodyPart = (int)part.BodyPartType;
                ballisticCollider = (int)part.BodyPartColliderType;
            }
        }
        catch (Exception ex)
        {
            if (!_partFailureWarned)
            {
                _partFailureWarned = true;
                Plugin.Logger.LogWarning($"[hit] 读取被击中部位失败（之后静默，按“读不到”处理）: {ex.Message}");
            }
        }

        NoteHitPartReadability(info, aggressorIsLocal, bodyPart >= 0);
        return HeadshotRules.Classify(bodyPart, ballisticCollider, infoCollider);
    }

    /// <summary>
    /// 自检：本机子弹命中一直读不到部位 = 这条路在这个游戏版本上不通，命中级爆头会静默失效。
    /// 与其让它像 0.6.1 以前那样悄悄坏掉，不如读到第一次成功就当没事，攒够 N 次全失败就告警一次。
    /// </summary>
    private static void NoteHitPartReadability(DamageInfo info, bool aggressorIsLocal, bool readable)
    {
        if (!aggressorIsLocal || (info.DamageType & EDamageType.Bullet) == 0) return;

        if (readable)
        {
            _partReadable++;
            return;
        }

        _partMissing++;
        if (_partReadable == 0 && _partMissing >= PartMissingWarnThreshold && !_partMissingWarned)
        {
            _partMissingWarned = true;
            Plugin.Logger.LogWarning(
                $"[hit] 本机已打出 {_partMissing} 次子弹命中，全部读不到被击中部位（HittedBallisticCollider 为空或不是 BodyPartCollider）——" +
                "命中级爆头不会生效；击杀级爆头不受影响。请打开诊断日志，看 [hit] 行的 part= / partCol= 字段。");
        }
    }

    // ------------------------------------------------------------------ 击杀

    private static void OnPlayerDead(Player dead, IPlayer killer, DamageInfo info, EBodyPart bodyPart)
    {
        try
        {
            ReconProbe.NoteKillEvent();

            bool victimIsLocal = dead != null && dead.IsYourPlayer;
            bool killerIsLocal = killer != null && killer.IsYourPlayer;

            // 探查局（路线图 S1）：受害者 ProfileId 必须能跨「命中」与「击杀」对上同一个人。
            // 只记本地玩家参与的击杀，避免 bot 混战时刷屏。
            if (Plugin.Cfg.DebugEnabled.Value && (victimIsLocal || killerIsLocal))
                ReconProbe.LogKill(dead, killer, victimIsLocal, killerIsLocal);

            // 我被打死：只记下「谁杀了我」，供之后判定「复仇者」。不产生任何 UI。
            if (victimIsLocal)
            {
                string killerName = SafeNickname(killer);
                var death = new LocalDeathRecord(killerName, NameKey.Normalize(killerName));
                FeedbackBus.EnqueueLocalDeath(death);
                return;
            }

            // 0.6 c：受害者不是我时，即使击杀者也不是我（bot 混战 / 队友击杀），也要把这条记录送到主线程 ——
            // 主线程用它去「我最近打过谁」的助攻表里查，决定要不要出助攻提示；
            // 击杀卡片 / 得分 / 连杀仍然只处理 KillerIsLocalPlayer = true 的记录。
            bool headshot = bodyPart == EBodyPart.Head;
            WildSpawnType role = SafeRole(dead);
            string botType = BotTypeMapping.GetBotType(role);
            string victimName = SafeNickname(dead);

            EDamageType damageType = SafeDamageType(info);

            var record = new KillRecord(
                victimName,
                NameKey.Normalize(victimName),
                SafeTargetKey(dead),
                SafeLevel(dead),
                role,
                botType,
                BotTypeMapping.IsPmc(botType),
                BotTypeMapping.IsBoss(botType),
                headshot,
                LocalizeBodyPart(bodyPart),
                SafeWeaponName(info),
                DamageMethod.Describe(damageType),
                DamageMethod.IsNotable(damageType),
                DamageMethod.IsMelee(damageType),
                DamageMethod.IsExplosive(damageType),
                DamageMethod.IsSniper(damageType),
                killerIsLocal ? SafeDistance(killer!, dead) : 0f,
                killerIsLocal,
                FreezeExperience(dead, killer, role));

            if (Plugin.Cfg.DebugEnabled.Value && (victimIsLocal || killerIsLocal))
            {
                Plugin.Logger.LogInfo(
                    $"[kill] victim={record.VictimName} lv={record.VictimLevel} role={record.Role} " +
                    $"bot={record.BotType} boss={record.VictimIsBoss} body={record.BodyPart} head={record.Headshot} " +
                    $"method={record.Method} weapon={record.Weapon} dist={record.Distance:0.#}");
            }

            FeedbackBus.EnqueueKill(record);
        }
        catch (Exception ex)
        {
            Plugin.Logger.LogError($"[events] OnPlayerDead 处理失败: {ex}");
        }
    }

    private static KillExperienceInput FreezeExperience(Player? dead, IPlayer? killer, WildSpawnType role)
    {
        try
        {
            var info = dead?.Profile?.Info;
            var settings = info?.Settings;
            var attacker = killer?.Profile?.Info;
            if (info == null || settings == null || attacker == null) return default;
            int side = role == WildSpawnType.pmcBEAR ? 2 : role == WildSpawnType.pmcUSEC ? 1 : (int)info.Side;
            bool sameGroup = !string.IsNullOrEmpty(info.GroupId) && !string.IsNullOrEmpty(attacker.GroupId)
                && string.Equals(info.GroupId, attacker.GroupId, StringComparison.Ordinal);
            return new KillExperienceInput(true, side, settings.Experience, sameGroup, dead!.IsAI);
        }
        catch { return default; }
    }

    // ------------------------------------------------------------------ 安全取值
    // 这些都在事件线程上跑，所以每步都要 try。interop 代理在对象销毁后访问会抛/崩。

    internal static string SafeNickname(Player? p)
    {
        if (p == null) return "Unknown";
        try
        {
            var n = p.Profile?.Info?.Nickname;
            return string.IsNullOrWhiteSpace(n) ? "Unknown" : n!;
        }
        catch { return "Unknown"; }
    }

    /// <summary>
    /// 目标标识（0.6 b）：<c>ProfileId</c> 优先，拿不到时退回归一化昵称。
    /// 在事件线程上把字符串抄出来，不让 interop 代理过界（AGENTS.md §3.4）。
    /// </summary>
    private static string SafeTargetKey(Player? p)
    {
        if (p == null) return string.Empty;
        try
        {
            var id = p.ProfileId;
            if (!string.IsNullOrWhiteSpace(id)) return id!;
        }
        catch { /* fallthrough */ }
        return NameKey.Normalize(SafeNickname(p));
    }

    private static string SafeNickname(IPlayer? p)
    {
        if (p == null) return "Unknown";
        try
        {
            var n = p.Profile?.Nickname;
            return string.IsNullOrWhiteSpace(n) ? "Unknown" : n!;
        }
        catch { return "Unknown"; }
    }

    private static int SafeLevel(Player? p)
    {
        if (p == null) return 0;
        try { return p.Profile?.Info?.Level ?? 0; }
        catch { return 0; }
    }

    private static WildSpawnType SafeRole(Player? p)
    {
        if (p == null) return WildSpawnType.assault;
        try { return p.Profile?.Info?.Settings?.Role ?? WildSpawnType.assault; }
        catch { return WildSpawnType.assault; }
    }

    private static EDamageType SafeDamageType(DamageInfo? info)
    {
        if (info == null) return EDamageType.Undefined;
#if SPT_MONO
        try { return info.Value.DamageType; }
#else
        try { return info.DamageType; }
#endif
        catch { return EDamageType.Undefined; }
    }

    private static string SafeWeaponName(DamageInfo info)
    {
        try
        {
            var item = info.Weapon;
            if (item == null) return DamageMethod.Describe(info.DamageType);

            try
            {
                var shortName = EFT.LocalizationExtensions.LocalizedShortName(item);
                if (!string.IsNullOrWhiteSpace(shortName)) return shortName!;
            }
            catch { /* fallthrough */ }

            try
            {
                var longName = EFT.LocalizationExtensions.LocalizedName(item);
                if (!string.IsNullOrWhiteSpace(longName)) return longName!;
            }
            catch { /* fallthrough */ }

            return DamageMethod.Describe(info.DamageType);
        }
        catch
        {
            return "?";
        }
    }

    private static float SafeDistance(IPlayer killer, Player? dead)
    {
        if (dead == null) return 0f;
        try { return Vector3.Distance(killer.Position, dead.Position); }
        catch { return 0f; }
    }

    /// <summary>
    /// <c>EBodyPart</c> → 中文部位名。
    ///
    /// **不要写成 <c>LocalizationExtensions.Localized(part)</c>。** 那里有一组泛型重载，
    /// 这个调用会命中 <c>Localized&lt;TEnum&gt;(TEnum, EStringCase)</c> —— 它用「枚举类型名/成员名」
    /// 拼 key 查本地化表，**查不到就把 key 原样返回**，于是击杀详情里会出现
    /// <c>EBodyPart/LeftLeg</c> 这种字符串（实测 bug）。改走 <see cref="BodyPartNames"/> 的确定性查表。
    /// </summary>
    internal static string LocalizeBodyPart(EBodyPart part)
        => BodyPartNames.Describe(part.ToString(), (int)part);

    /// <summary>
    /// 触发一个无参事件并记日志。
    ///
    /// 日志做了限流：历史上这里被一个错误的补丁(source: 方法体共享)高频调用，
    /// 刷了 24603 行并拖垮启动。事件本身照常触发，只是相同 reason 每 2 秒最多记一次。
    /// </summary>
    private static void Raise(Action? handler, string reason)
    {
        try
        {
            handler?.Invoke();
        }
        catch (Exception ex)
        {
            Plugin.Logger.LogError($"[events] {reason} 回调异常: {ex}");
            return;
        }

        float now = UnityEngine.Time.unscaledTime;
        if (string.Equals(reason, _lastRaiseReason, StringComparison.Ordinal) && now - _lastRaiseTime < 2f)
        {
            _suppressedRaises++;
            if (_suppressedRaises == 100)
            {
                Plugin.Logger.LogWarning($"[events] '{reason}' 正在高频触发（已抑制 100 次）—— 检查是不是有补丁打到了共享方法体上");
            }
            return;
        }

        _lastRaiseReason = reason;
        _lastRaiseTime = now;
        _suppressedRaises = 0;
        Plugin.Logger.LogInfo($"[events] {reason}");
    }

    private static string _lastRaiseReason = string.Empty;
    private static float _lastRaiseTime = -999f;
    private static int _suppressedRaises;
}
