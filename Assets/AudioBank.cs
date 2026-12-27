using System;
using System.Collections;
using System.IO;
using System.Threading.Tasks;
using AyaHitmarker.Game;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;

namespace AyaHitmarker.Assets;

internal enum SoundKind
{
    Hit = 0,
    HitHeadshot = 1,
    Kill = 2,
    KillHeadshot = 3,

    // ---- 0.6 d：可选连杀音效（文件不存在就回退普通击杀音效） ----
    DoubleKill = 4,
    TripleKill = 5,
    MultiKill = 6,
}

/// <summary>
/// 音效异步解码：后台线程把 OGG/MP3/WAV 解成 PCM，主线程用
/// <c>AudioClip.Create</c> + <c>SetData</c> 建 clip。
///
/// <para>
/// 1.3.5.1 起不能再走 <c>UnityWebRequestMultimedia.GetAudioClip</c>：Unity 6000.5.7f1 的
/// IL2CPP 构建把 <c>UnityEngine.UnityWebRequestAudioModule</c> 裁掉了，构造
/// <c>DownloadHandlerAudioClip</c> 会抛 <c>ICall ... Create_Injected was not resolved</c>。
/// 解码交给随插件发布的 libsndfile_x64.dll（WAV 另有纯 C# 兜底），
/// 播放路径仍然只读缓存，绝不在这里触发 IO。
/// </para>
///
/// <para>
/// clip 用 HideAndDontSave 防止资源清理；播放前和低频健康检查仍需验证元数据，
/// 因为场景切换可能把它销毁成 Unity 假 null。
/// </para>
/// </summary>
internal static class AudioBank
{
    internal static readonly AudioMetrics Metrics = new();
    private const int SlotCount = (int)SoundKind.MultiKill + 1;

    /// <summary>可选音效（双杀 / 三杀 / 四杀及以上）：文件缺失是正常情况，不按告警刷屏。</summary>
    private static bool IsOptional(SoundKind kind) => kind >= SoundKind.DoubleKill;

    private static readonly AudioClip?[] _clips = new AudioClip?[SlotCount];
    private static readonly string[] _sources = new string[SlotCount];

    /// <summary>0 = 待加载，1 = 已加载（仍须检查数据），2 = 失败/重试耗尽。</summary>
    private static readonly int[] _state = new int[SlotCount];

    /// <summary>每个槽位自己失败后允许的重试次数（场景切换可能带走 clip）。</summary>
    private static readonly int[] _retries = new int[SlotCount];

    private const int MaxRetries = 3;

    /// <summary>已解码 PCM（约 3 MB）。音频引擎重置后直接重建 clip，不再读盘解码。</summary>
    private static readonly DecodedAudio?[] _pcm = new DecodedAudio?[SlotCount];
    private static readonly string[] _pcmPaths = new string[SlotCount];

    private static bool _loading;

    internal static bool IsLoading => _loading;

    /// <summary>播放时发现 clip 不可用 → 置位；由 <c>AyaBehaviour</c> 在主线程重新起加载协程。</summary>
    internal static bool ReloadRequested { get; private set; }

    internal static void ConsumeReloadRequest() => ReloadRequested = false;

    /// <summary>有没有任何一个槽位是「已失败但还没用满重试次数」——用于决定要不要重新加载。</summary>
    internal static bool HasRetryableFailure()
    {
        for (int i = 0; i < SlotCount; i++)
        {
            if (_state[i] == 0 || (_state[i] == 2 && _retries[i] < MaxRetries)) return true;
        }
        return false;
    }

    /// <param name="keepPcm">true = 只重建 clip（引擎重置）；false = 文件可能换了，重新读盘。</param>
    internal static void Invalidate(bool resetRetries = false, bool keepPcm = false)
    {
        for (int i = 0; i < SlotCount; i++) ReleaseSlot(i);

        for (int i = 0; i < SlotCount; i++)
        {
            _state[i] = 0;
            _clips[i] = null;
            _sources[i] = string.Empty;
            if (resetRetries) _retries[i] = 0;
            if (!keepPcm) _pcm[i] = null;
        }
    }

    internal static AudioClip? Get(SoundKind kind)
    {
        int i = (int)kind;
        if (_state[i] != 1) return null;

        var clip = _clips[i];
        if (!IsUsable(clip, out string reason))
        {
            Metrics.NoteInvalid(i, AudioMetrics.NowMs);
            // 不碰 IO：这里只记状态，由 AyaBehaviour 的主线程协程异步恢复。
            _state[i] = 2;
            if (_retries[i] < MaxRetries)
            {
                _state[i] = 0;
                _retries[i]++;
                ReloadRequested = true;
            }
            Plugin.Logger.LogWarning($"[audio] {kind} 数据失效: {reason}，retry={_retries[i]}/{MaxRetries}");
            return null;
        }
        return clip;
    }

    /// <summary>主线程低频检查对象与数据完整性，避免场景切换后的第一发静音。</summary>
    internal static void CheckClipHealth()
    {
        if (_loading) return;
        for (int i = 0; i < SlotCount; i++)
        {
            if (_state[i] == 1) _ = Get((SoundKind)i);
        }
    }

    internal static string SourceOf(SoundKind kind)
    {
        var s = _sources[(int)kind];
        return string.IsNullOrEmpty(s) ? "<未加载>" : s;
    }

    internal static string DebugStatus()
    {
        var parts = new string[SlotCount];
        for (int i = 0; i < SlotCount; i++)
        {
            var clip = _clips[i];
            string alive = _state[i] != 1 ? "missing" : (IsUsable(clip, out string reason) ? "ok" : reason);
            parts[i] = $"{(SoundKind)i}={alive}(retry {_retries[i]})";
        }
        return string.Join(" ", parts);
    }

    /// <summary>托管迭代器。调用方负责 <c>StartCoroutine(LoadAll().WrapToIl2Cpp())</c>。</summary>
    internal static IEnumerator LoadAll()
    {
        if (_loading) yield break;
        _loading = true;

        try
        {
            Plugin.Logger.LogInfo($"[audio] 开始加载音效: {Plugin.SoundsDirectory}");

            for (int i = 0; i < SlotCount; i++)
            {
                if (_state[i] == 1)
                {
                    if (IsUsable(_clips[i], out _)) continue;
                    // 重载可能先于下一次健康轮询发现其余损坏槽，也要记首次观察时间。
                    Metrics.NoteInvalid(i, AudioMetrics.NowMs);
                }
                if (_state[i] == 2 && _retries[i] >= MaxRetries) continue;

                ReleaseSlot(i);
                var kind = (SoundKind)i;
                string? path = ResolvePath(kind);
                if (path == null)
                {
                    _state[i] = 2;
                    _retries[i] = MaxRetries;
                    if (IsOptional(kind))
                    {
                        Plugin.Logger.LogInfo($"[audio] {kind}: 可选音效未提供（回退普通击杀音效；候选: {string.Join(", ", CandidateNames(kind))}）");
                    }
                    else
                    {
                        Plugin.Logger.LogWarning($"[audio] {kind}: 在 Sounds/ 下没找到文件（候选: {string.Join(", ", CandidateNames(kind))}）");
                    }
                    continue;
                }

                // Unity StopCoroutine 不保证 Dispose 托管迭代器。外层显式释放时，
                // 也必须释放当前嵌套加载，回收尚未交给缓存的请求。
                var load = LoadOne(kind, path);
                using (load as IDisposable)
                {
                    yield return load;
                }
            }

            Plugin.Logger.LogInfo($"[audio] 加载完成 {DebugStatus()}");
        }
        finally
        {
            _loading = false;
        }
    }

    private static IEnumerator LoadOne(SoundKind kind, string path)
    {
        int i = (int)kind;

        var cached = string.Equals(_pcmPaths[i], path, StringComparison.OrdinalIgnoreCase) ? _pcm[i] : null;
        Task<DecodedAudio>? decodeTask = null;
        try
        {
            // 纯托管/PInvoke 解码放到线程池；主线程只负责 yield 等待和创建 AudioClip。
            decodeTask = cached != null
                ? Task.FromResult(cached)
                : Task.Run(() => AudioFileDecoder.Decode(path));
        }
        catch (Exception ex)
        {
            _state[i] = 2;
            Plugin.Logger.LogError($"[audio] {kind} 启动解码失败: {ex.Message} ({path})");
            yield break;
        }

        // 注意：yield return 不能出现在带 catch 的 try 里（CS1626），所以等待循环必须裸在外面。
        while (decodeTask != null && !decodeTask.IsCompleted) yield return null;

        DecodedAudio decoded;
        try
        {
            decoded = decodeTask!.GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            _state[i] = 2;
            Exception inner = ex is AggregateException agg && agg.InnerException != null ? agg.InnerException : ex;
            Plugin.Logger.LogError($"[audio] {kind} 解码失败: {inner.Message} ({path})");
            yield break;
        }

        AudioClip? clip = null;
        try
        {
            int channels = decoded.Channels;
            int frames = decoded.Samples.Length / channels;
            if (frames <= 0) throw new AudioDecodeException("解码后采样帧数为 0");

            clip = AudioClip.Create($"AyaHitmarker.{kind}", frames, channels, decoded.Frequency, false);
            if (clip == null) throw new AudioDecodeException("AudioClip.Create 返回 null");

            // 关键：不能直接传 float[]。interop 的 float[] → Il2CppStructArray<float>
            // 隐式转换在 SetData/GetData 上不会把数据真正拷进/拷出原生数组：
            // SetData 返回 true、GetData 返回 true，但读回来的峰值是 0（实机已验证）。
            // 显式建 Il2CppStructArray 再逐元素写入，GetData 的 peak 才等于原始 PCM。
            var nativeSamples = new Il2CppStructArray<float>(decoded.Samples.Length);
            for (int n = 0; n < decoded.Samples.Length; n++) nativeSamples[n] = decoded.Samples[n];
            if (!clip.SetData(nativeSamples, 0)) throw new AudioDecodeException("AudioClip.SetData 返回 false");

            // 再读回原生数组：SetData 返回 true 不代表真的写进了 clip（float[] 隐式转换就是这种坑）。
            float clipPeak = MeasureClipPeak(clip, decoded.Samples.Length);
            if (clipPeak <= 0.0001f)
                throw new AudioDecodeException($"clip 原生 PCM 峰值为 0（SetData 未写入，解码峰值={decoded.Peak:0.####}）");

            // 创建出来的 clip 通常已经是 Loaded；显式检查一次，失败就让外层重试。
            try { if (clip.loadState != AudioDataLoadState.Loaded) clip.LoadAudioData(); } catch { /* ignore */ }

            if (!IsUsable(clip, out string reason))
                throw new AudioDecodeException($"创建后的 clip 数据不可用: {reason}");

            clip.hideFlags = HideFlags.HideAndDontSave;
            _clips[i] = clip;
            _sources[i] = path;
            _pcm[i] = decoded;
            _pcmPaths[i] = path;
            _state[i] = 1;
            _retries[i] = 0;

            float peak = decoded.Peak;
            Plugin.Logger.LogInfo(
                $"[audio] {kind} <- {Path.GetFileName(path)} " +
                $"(len={clip.length:0.###}s samples={clip.samples} ch={clip.channels} freq={clip.frequency} " +
                $"loadState={SafeState(clip)} dataPeak={peak:0.####} clipPeak={clipPeak:0.####} " +
                $"format={decoded.Format} decoder={decoded.Decoder} flags={clip.hideFlags})");

            double? recoveryMs = Metrics.NoteRecovered(i, AudioMetrics.NowMs);
            if (recoveryMs.HasValue)
                Plugin.Logger.LogInfo($"[audio] {kind} 失效重载完成 recoveryMs={recoveryMs.Value:0}");
        }
        catch (Exception ex)
        {
            _state[i] = 2;
            if (clip != null)
            {
                try { UnityEngine.Object.Destroy(clip); } catch { /* ignore */ }
            }
            Plugin.Logger.LogError($"[audio] {kind} 创建 AudioClip 失败: {ex.Message} ({path})");
        }
    }

    private static bool IsUsable(AudioClip? clip, out string reason)
    {
        if (clip == null)
        {
            reason = "destroyed";
            return false;
        }
        try
        {
            int samples = clip.samples, channels = clip.channels, frequency = clip.frequency;
            float length = clip.length;
            var state = clip.loadState;
            if (AudioClipHealth.IsUsable(samples, channels, frequency, length,
                    state == AudioDataLoadState.Loaded))
            {
                reason = "ok";
                return true;
            }
            reason = $"invalid(len={length:0.###}s samples={samples} ch={channels} freq={frequency} state={state})";
        }
        catch (Exception ex) { reason = $"unreadable({ex.Message})"; }
        return false;
    }

    private static void ReleaseSlot(int i)
    {
        var clip = _clips[i];
        _clips[i] = null;
        _state[i] = 0;
        _sources[i] = string.Empty;
        // HideAndDontSave 需要显式销毁，不能等资源清理回收。
        if (clip != null) UnityEngine.Object.Destroy(clip);
    }

    /// <summary>仅调试脚本调用：制造非 null 但数据未就绪的 clip，验证健康检查恢复。</summary>
    internal static void DebugUnloadData()
    {
        for (int i = 0; i < SlotCount; i++)
        {
            var clip = _clips[i];
            if (clip != null)
                Plugin.Logger.LogInfo($"[audio] debug unload {(SoundKind)i}: {clip.UnloadAudioData()}");
        }
    }

    private static string SafeState(AudioClip clip)
    {
        try { return clip.loadState.ToString(); }
        catch { return "?"; }
    }

    /// <summary>用 Il2CppStructArray 读回 clip 的原生 PCM 峰值（float[] 重载在 interop 里读不出数据）。</summary>
    private static float MeasureClipPeak(AudioClip clip, int sampleCount)
    {
        try
        {
            var buffer = new Il2CppStructArray<float>(sampleCount);
            if (!clip.GetData(buffer, 0)) return 0f;
            float peak = 0f;
            for (int i = 0; i < buffer.Length; i++)
            {
                float v = buffer[i] < 0f ? -buffer[i] : buffer[i];
                if (v > peak) peak = v;
            }
            return peak;
        }
        catch
        {
            return 0f;
        }
    }

    /// <summary>配置里的绝对/相对路径优先，其次按 <c>Sounds/</c> 下的约定文件名找。</summary>
    private static string? ResolvePath(SoundKind kind)
    {
        string configured = kind switch
        {
            SoundKind.Hit => Plugin.Cfg.SoundFileHit.Value,
            SoundKind.HitHeadshot => Plugin.Cfg.SoundFileHitHeadshot.Value,
            SoundKind.Kill => Plugin.Cfg.SoundFileKill.Value,
            SoundKind.KillHeadshot => Plugin.Cfg.SoundFileKillHeadshot.Value,
            SoundKind.DoubleKill => Plugin.Cfg.SoundFileDoubleKill.Value,
            SoundKind.TripleKill => Plugin.Cfg.SoundFileTripleKill.Value,
            SoundKind.MultiKill => Plugin.Cfg.SoundFileMultiKill.Value,
            _ => Plugin.Cfg.SoundFileKillHeadshot.Value,
        };

        if (!string.IsNullOrWhiteSpace(configured))
        {
            string p = configured.Trim();
            if (!Path.IsPathRooted(p)) p = Path.Combine(Plugin.PluginDirectory, p);
            if (File.Exists(p)) return p;
            Plugin.Logger.LogWarning($"[audio] 配置里指定的文件不存在，回退到 Sounds/: {p}");
        }

        string dir = Plugin.SoundsDirectory;
        if (!Directory.Exists(dir)) return null;

        foreach (var name in CandidateNames(kind))
        {
            string candidate = Path.Combine(dir, name);
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    private static string[] CandidateNames(SoundKind kind) => kind switch
    {
        SoundKind.Hit => new[] { "hit.ogg", "hit.wav", "hit.mp3" },
        SoundKind.HitHeadshot => new[] { "headshot_hit.ogg", "hit_headshot.ogg", "headshot_hit.wav", "headshot_hit.mp3" },
        SoundKind.Kill => new[] { "kill.ogg", "kill.wav", "kill.mp3" },
        SoundKind.KillHeadshot => new[] { "headshot_kill.ogg", "kill_headshot.ogg", "headshot_kill.wav", "headshot_kill.mp3" },
        SoundKind.DoubleKill => new[] { "double_kill.ogg", "double_kill.wav", "double_kill.mp3" },
        SoundKind.TripleKill => new[] { "triple_kill.ogg", "triple_kill.wav", "triple_kill.mp3" },
        SoundKind.MultiKill => new[] { "multi_kill.ogg", "multi_kill.wav", "multi_kill.mp3" },
        _ => new[] { "headshot_kill.ogg", "kill_headshot.ogg", "headshot_kill.wav", "headshot_kill.mp3" },
    };
}
