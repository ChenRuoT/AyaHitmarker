using System;
using AyaHitmarker.Assets;
using AyaHitmarker.Game;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;

namespace AyaHitmarker.Audio;

/// <summary>
/// 唯一的 AudioSource 宿主。
///
/// <para>
/// **音频源配置刻意保持和旧 Mono 项目一致**（只有 <c>playOnAwake=false</c> / <c>spatialBlend=0</c> /
/// <c>volume=1</c>）。我曾额外加上 <c>ignoreListenerPause</c> 和
/// <c>bypassEffects / bypassListenerEffects / bypassReverbZones</c> 想去躲开游戏的音频链 ——
/// 结果反而更可能躲掉了出声的那一环：这个版本的 EFT 用 **Meta XR Audio** 做空间音频
/// （启动日志：<c>Applying Acoustic Propagation Settings: acoustic model = AcousticRayTracing</c>），
/// 而 Unity 文档明确写着 <c>bypassEffects</c> 会一并绕过 **AudioListener** 上的效果。
/// 现在这些都改成默认关闭的排障开关。
/// </para>
///
/// GameObject 标记 <c>DontDestroyOnLoad</c>，并在每次播放前做存活检查。
/// </summary>
internal sealed class SoundPlayer
{
    private GameObject? _go;
    private AudioSource? _source;
    private bool _envLogged;

    private static readonly bool[] _warned = new bool[(int)SoundKind.MultiKill + 1];

    internal void Shutdown()
    {
        _source = null;
        if (_go != null)
        {
            try { UnityEngine.Object.Destroy(_go); } catch { /* ignore */ }
            _go = null;
        }
        _envLogged = false;
    }

    internal void PlayHit(bool headshot) => Play(headshot ? SoundKind.HitHeadshot : SoundKind.Hit);

    internal void PlayKill(bool headshot) => Play(headshot ? SoundKind.KillHeadshot : SoundKind.Kill);

    /// <summary>调试脚本专用：播放后立刻回报 AudioSource 状态，确认播放链路真的走通了。</summary>
    internal void DebugPlay(SoundKind kind)
    {
        Play(kind);
        try
        {
            var source = _source;
            var clip = AudioBank.Get(kind);
            Plugin.Logger.LogInfo(
                $"[audio] debug play {kind}: source={(source == null ? "null" : "ok")} " +
                $"clip={(clip == null ? "null" : clip.name)} " +
                $"isPlaying={(source != null && source.isPlaying)} " +
                $"clipState={(clip == null ? "?" : SafeClipState(clip))}");
        }
        catch (Exception ex)
        {
            Plugin.Logger.LogWarning($"[audio] debug play 状态读取失败: {ex.Message}");
        }
    }

    /// <summary>
    /// 调试脚本专用自检：不依赖磁盘文件，直接验证
    /// <c>AudioClip.Create</c> / <c>SetData</c> / <c>GetData</c> / <c>PlayOneShot</c>
    /// 这条新解码路径在当前客户端是否可用。
    /// </summary>
    internal void DebugSelfTest()
    {
        AudioClip? clip = null;
        try
        {
            const int frequency = 44100;
            int frames = frequency / 2;
            var data = new float[frames];
            for (int i = 0; i < frames; i++)
                data[i] = (float)Math.Sin(2.0 * Math.PI * 440.0 * i / frequency) * 0.2f;

            clip = AudioClip.Create("AyaHitmarker.SelfTest", frames, 1, frequency, false);
            if (clip == null)
            {
                Plugin.Logger.LogError("[audio] selftest: AudioClip.Create 返回 null");
                return;
            }

            // 必须显式 Il2CppStructArray：float[] 隐式转换在 SetData/GetData 上不会真正拷贝数据。
            var nativeIn = new Il2CppStructArray<float>(data.Length);
            for (int i = 0; i < data.Length; i++) nativeIn[i] = data[i];
            bool set = clip.SetData(nativeIn, 0);
            var nativeOut = new Il2CppStructArray<float>(frames);
            bool got = clip.GetData(nativeOut, 0);
            float peak = 0f;
            for (int i = 0; i < nativeOut.Length; i++)
            {
                float v = nativeOut[i] < 0f ? -nativeOut[i] : nativeOut[i];
                if (v > peak) peak = v;
            }

            Plugin.Logger.LogInfo(
                $"[audio] selftest: create=ok setData={set} getData={got} " +
                $"samples={clip.samples} ch={clip.channels} freq={clip.frequency} " +
                $"len={clip.length:0.###} state={SafeClipState(clip)} peak={peak:0.####}");

            var source = EnsureSource();
            if (source == null)
            {
                Plugin.Logger.LogError("[audio] selftest: AudioSource 创建失败");
                return;
            }

            ApplySpatialMode(source);
            source.PlayOneShot(clip, 0.5f);
            Plugin.Logger.LogInfo($"[audio] selftest play: isPlaying={source.isPlaying} srcVol={source.volume} spatial={source.spatialBlend}");
        }
        catch (Exception ex)
        {
            Plugin.Logger.LogError($"[audio] selftest 失败: {ex}");
        }
        finally
        {
            if (clip != null)
            {
                // 延迟销毁：立刻销毁会把刚开始播的自检音切掉（以前自检永远没有声音）。
                try { UnityEngine.Object.Destroy(clip, 1f); } catch { /* ignore */ }
            }
        }
    }

    private static string SafeClipState(AudioClip clip)
    {
        try { return clip.loadState.ToString(); }
        catch { return "?"; }
    }

    /// <summary>
    /// 0.6 d：连杀音效。tier = 本次连杀的第几杀（2 = 双杀 …）。
    /// 音效文件缺失或开关关闭时**回退普通击杀音效**（不静音、不额外叠一层）。
    /// </summary>
    internal void PlayMultiKill(int tier, bool headshot)
    {
        var cfg = Plugin.Cfg;
        if (!cfg.SoundMultiKillEnabled.Value)
        {
            PlayKill(headshot);
            return;
        }

        var kind = tier >= 4 ? SoundKind.MultiKill
            : tier == 3 ? SoundKind.TripleKill
            : SoundKind.DoubleKill;

        // 可选文件没提供：直接回退普通击杀音效。不要在 Play 里走一遍告警。
        if (AudioBank.Get(kind) == null)
        {
            if (cfg.DebugEnabled.Value)
                Plugin.Logger.LogInfo($"[audio] {kind} 不可用，回退普通击杀音效（tier={tier}）");
            PlayKill(headshot);
            return;
        }

        Play(kind);
    }

    private void Play(SoundKind kind)
    {
        var cfg = Plugin.Cfg;

        // 每一条提前返回都必须说得出理由（上一版 `clip == null` 静默返回，排查成本极高）
        if (!cfg.SoundEnabled.Value)
        {
            AudioBank.Metrics.NoteSilent(AudioMetrics.SilentReason.Disabled);
            WarnOnce(kind, "总开关关闭");
            return;
        }

        bool isKill = kind >= SoundKind.Kill;
        if (isKill ? !cfg.SoundKillEnabled.Value : !cfg.SoundHitEnabled.Value)
        {
            AudioBank.Metrics.NoteSilent(AudioMetrics.SilentReason.Disabled);
            WarnOnce(kind, isKill ? "击杀音效开关关闭" : "命中音效开关关闭");
            return;
        }

        try
        {
            // 还没加载完就跳过，绝不在这里触发加载（那会把 IO 拉进战斗热路径）
            var clip = AudioBank.Get(kind);
            if (clip == null)
            {
                AudioBank.Metrics.NoteSilent(AudioMetrics.SilentReason.MissingClip);
                // 注意这里要区分两种完全不同的失败：还没加载好 vs clip 被销毁。
                // 上一版把两者写成同一句话，多花了一轮排查。
                WarnOnce(kind, $"clip 不可用 [{AudioBank.DebugStatus()}]" +
                               (AudioBank.ReloadRequested ? "，已请求重载" : ""));
                return;
            }

            var source = EnsureSource();
            if (source == null)
            {
                AudioBank.Metrics.NoteSilent(AudioMetrics.SilentReason.Other);
                WarnOnce(kind, "AudioSource 创建失败");
                return;
            }

            float vol = cfg.SoundMasterVolume.Value * (kind switch
            {
                SoundKind.Hit => cfg.SoundHitVolume.Value,
                SoundKind.HitHeadshot => cfg.SoundHitHeadshotVolume.Value,
                SoundKind.Kill => cfg.SoundKillVolume.Value,
                SoundKind.KillHeadshot => cfg.SoundKillHeadshotVolume.Value,
                // 连杀音效跟击杀音效共用音量，设置页不再多一个滑条
                _ => cfg.SoundKillVolume.Value,
            });

            if (vol <= 0.0001f)
            {
                AudioBank.Metrics.NoteSilent(AudioMetrics.SilentReason.ZeroVolume);
                WarnOnce(kind, "音量算下来是 0");
                return;
            }

            ApplySpatialMode(source);

            source.PlayOneShot(clip, Mathf.Clamp(vol, 0f, 1f));

            if (cfg.DebugEnabled.Value) LogPlayback(kind, clip, source, vol);
            _warned[(int)kind] = false;
        }
        catch (Exception ex)
        {
            AudioBank.Metrics.NoteSilent(AudioMetrics.SilentReason.Other);
            Plugin.Logger.LogError($"[audio] 播放 {kind} 失败: {ex}");
        }
    }

    /// <summary>同一种原因每种音效只告警一次，避免战斗里每枪刷屏。</summary>
    private static void WarnOnce(SoundKind kind, string reason)
    {
        int i = (int)kind;
        if (_warned[i]) return;
        _warned[i] = true;
        Plugin.Logger.LogWarning($"[audio] {kind} 未播放: {reason}（同类原因只提示一次）");
    }

    private AudioSource? EnsureSource()
    {
        // Unity 对已销毁对象的重载 == 会返回 true，所以这里能正确识别"原生对象已没了"
        if (_go != null && _source != null)
        {
            if (!_envLogged) LogEnvironment(_source);
            return _source;
        }

        var cfg = Plugin.Cfg;

        _go = new GameObject("AyaHitmarker.AudioSource");
        UnityEngine.Object.DontDestroyOnLoad(_go);

        _source = _go.AddComponent<AudioSource>();
        // ==== 以下三项与旧 Mono 项目完全一致 ====
        _source.playOnAwake = false;
        _source.spatialBlend = 0f;
        _source.volume = 1f;
        // 战局里同时发声超过引擎上限时，Unity 先把低优先级声源静音（默认 128，同级先静音量小的）。
        // 提示音必须听得到，用最高优先级 0。
        _source.priority = 0;
        // ==== 以下为排障开关，默认全部关闭（见类注释） ====
        _source.ignoreListenerPause = cfg.SoundIgnoreListenerPause.Value;
        _source.bypassEffects = cfg.SoundBypassEffects.Value;
        _source.bypassListenerEffects = cfg.SoundBypassEffects.Value;
        _source.bypassReverbZones = cfg.SoundBypassEffects.Value;

        ApplySpatialMode(_source);
        LogEnvironment(_source);
        return _source;
    }

    /// <summary>2D 或 3D-跟随相机。3D 模式下位置每帧由 <c>Tick</c> 更新。</summary>
    private void ApplySpatialMode(AudioSource source)
    {
        bool spatial3D = Plugin.Cfg.SoundSpatialMode.Value == SpatialMode.FollowCamera3D;
        if (Mathf.Approximately(source.spatialBlend, spatial3D ? 1f : 0f)) return;

        source.spatialBlend = spatial3D ? 1f : 0f;
        if (spatial3D)
        {
            source.rolloffMode = AudioRolloffMode.Linear;
            source.minDistance = 1f;
            source.maxDistance = 100000f;   // 别让距离衰减把声音吃掉
            source.dopplerLevel = 0f;
        }
    }

    /// <summary>3D 模式下让声源跟着相机（主线程每帧调用，成本可忽略）。</summary>
    internal void Tick()
    {
        if (_go == null || _source == null) return;
        if (Plugin.Cfg.SoundSpatialMode.Value != SpatialMode.FollowCamera3D) return;

        try
        {
            var cam = Camera.main;
            if (cam != null) _go.transform.position = cam.transform.position;
        }
        catch { /* ignore */ }
    }

    private void LogEnvironment(AudioSource source)
    {
        _envLogged = true;
        try
        {
            int listeners = -1;
            try { listeners = UnityEngine.Object.FindObjectsOfType<AudioListener>().Length; }
            catch { /* 拿不到就算了 */ }

            string sampleRate, driver;
            try
            {
                sampleRate = AudioSettings.outputSampleRate.ToString();
                driver = AudioSettings.driverCapabilities.ToString();
            }
            catch { sampleRate = "?"; driver = "?"; }

            Plugin.Logger.LogInfo(
                $"[audio] AudioSource ready: enabled={source.enabled} volume={source.volume} " +
                $"spatialBlend={source.spatialBlend} mute={source.mute} " +
                $"bypassEffects={source.bypassEffects} ignorePause={source.ignoreListenerPause} " +
                $"| listenerVol={AudioListener.volume} pause={AudioListener.pause} " +
                $"listeners={listeners} sampleRate={sampleRate} driver={driver}");

            if (listeners == 0)
            {
                Plugin.Logger.LogWarning("[audio] 场景里找不到任何 AudioListener —— 这就是没声音的原因");
            }
        }
        catch (Exception ex)
        {
            Plugin.Logger.LogWarning($"[audio] 读取音频环境失败: {ex.Message}");
        }
    }

    private static void LogPlayback(SoundKind kind, AudioClip clip, AudioSource source, float vol)
    {
        try
        {
            string state;
            try { state = clip.loadState.ToString(); } catch { state = "?"; }

            Plugin.Logger.LogInfo(
                $"[audio] play {kind}: clip={clip.name} len={clip.length:0.###}s samples={clip.samples} " +
                $"ch={clip.channels} freq={clip.frequency} loadState={state} " +
                $"vol={vol:0.##} srcVol={source.volume} spatial={source.spatialBlend} isPlaying={source.isPlaying}");
        }
        catch (Exception ex)
        {
            Plugin.Logger.LogWarning($"[audio] 播放诊断日志失败: {ex.Message}");
        }
    }
}
