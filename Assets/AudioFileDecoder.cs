using System;
using System.IO;

namespace AyaHitmarker.Assets;

internal sealed class AudioDecodeException : Exception
{
    internal AudioDecodeException(string message) : base(message) { }
}

/// <summary>
/// 音效文件 → PCM 的统一入口。优先用 libsndfile（OGG/MP3/FLAC/WAV 都吃），
/// 它不可用时 WAV 回退到纯 C# 的 <see cref="WavDecoder"/>。
/// </summary>
internal static class AudioFileDecoder
{
    internal static DecodedAudio Decode(string path)
    {
        if (!File.Exists(path))
            throw new AudioDecodeException($"文件不存在: {path}");

        string extension = Path.GetExtension(path).ToLowerInvariant();
        string sndError = string.Empty;

        if (SndFileDecoder.TryLoad(out sndError))
        {
            if (SndFileDecoder.TryDecode(path, out var decoded, out string error) && decoded != null)
                return decoded;

            // libsndfile 偶尔会拒绝某些写坏的 WAV；内置解析器更宽容，作为兜底。
            if (extension == ".wav")
                return DecodeWav(path, error);

            throw new AudioDecodeException($"libsndfile 解码失败: {error}");
        }

        if (extension == ".wav")
            return DecodeWav(path, sndError);

        throw new AudioDecodeException(
            $"没有可用的音频解码器（{sndError}）；OGG/MP3/FLAC 需要 libsndfile_x64.dll，只有 WAV 能走内置解码");
    }

    private static DecodedAudio DecodeWav(string path, string sndError)
    {
        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(path);
        }
        catch (Exception ex)
        {
            throw new AudioDecodeException($"读取 WAV 失败: {ex.Message}");
        }

        if (WavDecoder.TryDecode(bytes, out var decoded, out string error) && decoded != null)
            return decoded;

        throw new AudioDecodeException(
            string.IsNullOrEmpty(sndError)
                ? $"WAV 解码失败: {error}"
                : $"WAV 解码失败: {error}（libsndfile: {sndError}）");
    }
}
