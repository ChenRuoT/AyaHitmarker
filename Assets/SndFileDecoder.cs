using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace AyaHitmarker.Assets;

/// <summary>
/// 通过随插件发布的 <c>libsndfile_x64.dll</c> 解码 OGG / MP3 / FLAC / WAV。
///
/// <para>
/// 为什么不用 Unity 自带的 <c>UnityWebRequestMultimedia.GetAudioClip</c>：
/// EFT 1.3.5.1（Unity 6000.5.7f1）的 IL2CPP 构建把 <c>UnityEngine.UnityWebRequestAudioModule</c>
/// 整个裁掉了，<c>DownloadHandlerAudioClip::Create_Injected</c> 在运行期不存在，
/// 构造 handler 会抛 <c>ICall ... was not resolved</c>。而 <c>AudioClip.Create</c> +
/// <c>SetData</c> 的托管路径仍在（Cpp2IL 能看到原生方法指针），所以我们自己解码 PCM。
/// </para>
///
/// <para>
/// 这个类只做纯解码，所有调用都发生在后台线程；创建 <c>AudioClip</c> 由主线程的
/// <see cref="AudioBank"/> 协程完成。
/// </para>
/// </summary>
internal static class SndFileDecoder
{
    private const int SfmRead = 0x10;
    private const int ReadChunkFrames = 4096;

    [StructLayout(LayoutKind.Sequential)]
    private struct SfInfo
    {
        public long Frames;
        public int SampleRate;
        public int Channels;
        public int Format;
        public int Sections;
        public int Seekable;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private delegate IntPtr SfWcharOpenDelegate([MarshalAs(UnmanagedType.LPWStr)] string path, int mode, ref SfInfo info);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr SfOpenDelegate(IntPtr path, int mode, ref SfInfo info);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate long SfReadfFloatDelegate(IntPtr file, [Out] float[] buffer, long frames);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int SfCloseDelegate(IntPtr file);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr SfStrErrorDelegate(IntPtr file);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr SfVersionStringDelegate();

    private static readonly object Gate = new();
    private static bool _initialized;
    private static bool _available;
    private static string _loadError = "未尝试加载";
    private static string _path = string.Empty;
    private static string _version = "?";

    private static SfWcharOpenDelegate? _openW;
    private static SfOpenDelegate? _openA;
    private static SfReadfFloatDelegate? _readfFloat;
    private static SfCloseDelegate? _close;
    private static SfStrErrorDelegate? _strError;

    internal static bool IsAvailable
    {
        get { lock (Gate) return _available; }
    }

    internal static string LoadError
    {
        get { lock (Gate) return _loadError; }
    }

    internal static bool TryLoad(out string error)
    {
        lock (Gate)
        {
            if (_initialized)
            {
                error = _loadError;
                return _available;
            }

            _initialized = true;
            string last = "找不到 libsndfile_x64.dll";

            foreach (string candidate in Candidates())
            {
                if (!File.Exists(candidate)) continue;
                if (TryLoadPath(candidate, out string candidateError))
                {
                    _available = true;
                    _loadError = string.Empty;
                    _path = candidate;
                    Plugin.Logger.LogInfo($"[audio] libsndfile {_version} 已加载: {candidate}");
                    error = string.Empty;
                    return true;
                }
                last = $"{candidate}: {candidateError}";
            }

            // 最后再让系统按名字找一次（PATH / 游戏目录 / BepInEx 目录）
            if (TryLoadPath("libsndfile_x64.dll", out string byNameError))
            {
                _available = true;
                _loadError = string.Empty;
                _path = "libsndfile_x64.dll";
                Plugin.Logger.LogInfo($"[audio] libsndfile {_version} 已加载（系统搜索路径）");
                error = string.Empty;
                return true;
            }
            last = $"{last}; 按名字加载: {byNameError}";

            _available = false;
            _loadError = last;
            Plugin.Logger.LogWarning($"[audio] libsndfile 不可用: {last}；WAV 会回退到内置解码器，OGG/MP3 将无法播放");
            error = last;
            return false;
        }
    }

    private static IEnumerable<string> Candidates()
    {
        yield return Path.Combine(Plugin.PluginDirectory, "libsndfile_x64.dll");
        yield return Path.Combine(Plugin.PluginDirectory, "Native", "libsndfile_x64.dll");
        yield return Path.Combine(AppContext.BaseDirectory, "libsndfile_x64.dll");
        yield return Path.Combine(Environment.CurrentDirectory, "libsndfile_x64.dll");
    }

    private static bool TryLoadPath(string path, out string error)
    {
        error = string.Empty;
        IntPtr lib = IntPtr.Zero;
        try
        {
            lib = NativeLibrary.Load(path);
            IntPtr pOpenW = TryGetExport(lib, "sf_wchar_open");
            IntPtr pOpenA = TryGetExport(lib, "sf_open");
            IntPtr pRead = NativeLibrary.GetExport(lib, "sf_readf_float");
            IntPtr pClose = NativeLibrary.GetExport(lib, "sf_close");
            IntPtr pError = NativeLibrary.GetExport(lib, "sf_strerror");

            if (pOpenW == IntPtr.Zero && pOpenA == IntPtr.Zero)
            {
                error = "没有 sf_wchar_open / sf_open 导出";
                NativeLibrary.Free(lib);
                return false;
            }

            var openW = pOpenW == IntPtr.Zero
                ? null
                : Marshal.GetDelegateForFunctionPointer<SfWcharOpenDelegate>(pOpenW);
            var openA = pOpenA == IntPtr.Zero
                ? null
                : Marshal.GetDelegateForFunctionPointer<SfOpenDelegate>(pOpenA);
            var read = Marshal.GetDelegateForFunctionPointer<SfReadfFloatDelegate>(pRead);
            var close = Marshal.GetDelegateForFunctionPointer<SfCloseDelegate>(pClose);
            var strError = Marshal.GetDelegateForFunctionPointer<SfStrErrorDelegate>(pError);

            string version = "?";
            IntPtr pVersion = TryGetExport(lib, "sf_version_string");
            if (pVersion != IntPtr.Zero)
            {
                var getVersion = Marshal.GetDelegateForFunctionPointer<SfVersionStringDelegate>(pVersion);
                IntPtr v = getVersion();
                if (v != IntPtr.Zero) version = Marshal.PtrToStringAnsi(v) ?? "?";
            }

            _openW = openW;
            _openA = openA;
            _readfFloat = read;
            _close = close;
            _strError = strError;
            _version = version;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            if (lib != IntPtr.Zero)
            {
                try { NativeLibrary.Free(lib); } catch { /* ignore */ }
            }
            return false;
        }
    }

    private static IntPtr TryGetExport(IntPtr lib, string name)
    {
        return NativeLibrary.TryGetExport(lib, name, out IntPtr address) ? address : IntPtr.Zero;
    }

    internal static bool TryDecode(string path, out DecodedAudio? audio, out string error)
    {
        audio = null;
        if (!TryLoad(out error)) return false;

        IntPtr file = IntPtr.Zero;
        IntPtr utf8Path = IntPtr.Zero;
        var info = new SfInfo();

        try
        {
            if (_openW != null)
            {
                file = _openW(path, SfmRead, ref info);
            }
            else
            {
                byte[] bytes = Encoding.UTF8.GetBytes(path + "\0");
                utf8Path = Marshal.AllocHGlobal(bytes.Length);
                Marshal.Copy(bytes, 0, utf8Path, bytes.Length);
                file = _openA!(utf8Path, SfmRead, ref info);
            }

            if (file == IntPtr.Zero)
            {
                error = "libsndfile 打不开文件: " + LastError();
                return false;
            }

            int channels = info.Channels;
            int sampleRate = info.SampleRate;
            if (channels < 1 || channels > 8)
            {
                error = $"libsndfile 返回的声道数不支持: {channels}";
                return false;
            }
            if (sampleRate < 1000 || sampleRate > 384000)
            {
                error = $"libsndfile 返回的采样率不支持: {sampleRate}";
                return false;
            }

            // 有些格式（尤其是流式 MP3）frames 可能是 0/负数；按块读，不依赖它。
            int capacity = 0;
            if (info.Frames > 0 && info.Frames <= int.MaxValue / channels)
                capacity = (int)info.Frames * channels;

            var samples = new List<float>(capacity);
            var buffer = new float[ReadChunkFrames * channels];

            while (true)
            {
                long got = _readfFloat!(file, buffer, ReadChunkFrames);
                if (got < 0)
                {
                    error = "libsndfile 读取失败: " + LastError();
                    return false;
                }
                if (got == 0) break;

                int count = checked((int)got * channels);
                for (int i = 0; i < count; i++)
                {
                    float v = buffer[i];
                    if (!float.IsFinite(v)) v = 0f;
                    samples.Add(v);
                }

                if (got < ReadChunkFrames) break;
            }

            if (samples.Count == 0)
            {
                error = "libsndfile 解码结果为空";
                return false;
            }

            string label = Path.GetExtension(path).ToLowerInvariant() switch
            {
                ".ogg" => "OGG/Vorbis",
                ".mp3" => "MP3",
                ".wav" => "WAV",
                ".flac" => "FLAC",
                _ => "audio",
            };

            audio = new DecodedAudio(samples.ToArray(), channels, sampleRate, label, "libsndfile " + _version);
            error = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
        finally
        {
            if (file != IntPtr.Zero && _close != null)
            {
                try { _close(file); } catch { /* ignore */ }
            }
            if (utf8Path != IntPtr.Zero) Marshal.FreeHGlobal(utf8Path);
        }
    }

    private static string LastError()
    {
        try
        {
            if (_strError == null) return "?";
            IntPtr p = _strError(IntPtr.Zero);
            return p == IntPtr.Zero ? "?" : (Marshal.PtrToStringAnsi(p) ?? "?");
        }
        catch
        {
            return "?";
        }
    }
}
