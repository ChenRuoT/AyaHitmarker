using System;
using System.Buffers.Binary;
using System.Text;

namespace AyaHitmarker.Assets;

/// <summary>解码后的 PCM 音效：交错排列的 float 采样 + 元数据。</summary>
internal sealed class DecodedAudio
{
    internal DecodedAudio(float[] samples, int channels, int frequency, string format, string decoder)
    {
        Samples = samples;
        Channels = channels;
        Frequency = frequency;
        Format = format;
        Decoder = decoder;
    }

    internal float[] Samples { get; }
    internal int Channels { get; }
    internal int Frequency { get; }
    internal string Format { get; }
    internal string Decoder { get; }

    internal int FrameCount => Channels > 0 ? Samples.Length / Channels : 0;

    internal float Peak
    {
        get
        {
            float peak = 0f;
            for (int i = 0; i < Samples.Length; i++)
            {
                float v = Samples[i] < 0f ? -Samples[i] : Samples[i];
                if (v > peak) peak = v;
            }
            return peak;
        }
    }
}

/// <summary>
/// 纯 C# 的 RIFF/WAVE 解码器。只做 PCM / IEEE float 两种最常见的格式，
/// 用来在 <c>libsndfile_x64.dll</c> 缺失时仍能播放 WAV，也方便离线测试。
/// </summary>
internal static class WavDecoder
{
    internal static bool TryDecode(byte[] bytes, out DecodedAudio? audio, out string error)
    {
        audio = null;
        error = string.Empty;

        if (bytes.Length < 12 ||
            bytes[0] != (byte)'R' || bytes[1] != (byte)'I' || bytes[2] != (byte)'F' || bytes[3] != (byte)'F' ||
            bytes[8] != (byte)'W' || bytes[9] != (byte)'A' || bytes[10] != (byte)'V' || bytes[11] != (byte)'E')
        {
            error = "不是 RIFF/WAVE 文件";
            return false;
        }

        int fmtOffset = -1, fmtSize = 0;
        int dataOffset = -1, dataSize = 0;
        int pos = 12;

        while (pos >= 0 && pos + 8 <= bytes.Length)
        {
            string id = Encoding.ASCII.GetString(bytes, pos, 4);
            uint declared = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(pos + 4, 4));
            int chunkData = pos + 8;
            long chunkEnd = (long)chunkData + declared;

            if (id == "fmt ")
            {
                fmtOffset = chunkData;
                fmtSize = (int)Math.Min((long)declared, bytes.Length - chunkData);
            }
            else if (id == "data")
            {
                dataOffset = chunkData;
                // 有些写坏的 WAV 会把 data 长度写成 0xFFFFFFFF；这里以实际文件长度为准。
                long available = bytes.Length - chunkData;
                dataSize = (int)Math.Min((long)Math.Min(declared, (uint)available), available);
            }

            if (chunkEnd > bytes.Length) break;
            pos = (int)(chunkEnd + (declared & 1u));
        }

        if (fmtOffset < 0 || fmtSize < 16)
        {
            error = "缺少 fmt 块";
            return false;
        }
        if (dataOffset < 0 || dataSize <= 0)
        {
            error = "缺少 data 块";
            return false;
        }

        ushort format = ReadU16(bytes, fmtOffset);
        int channels = ReadU16(bytes, fmtOffset + 2);
        uint sampleRate = ReadU32(bytes, fmtOffset + 4);
        int blockAlign = ReadU16(bytes, fmtOffset + 12);
        int bitsPerSample = ReadU16(bytes, fmtOffset + 14);

        // WAVE_FORMAT_EXTENSIBLE：真正的格式在 SubFormat GUID 的前 2 个字节。
        if (format == 0xFFFE && fmtSize >= 40)
            format = ReadU16(bytes, fmtOffset + 24);

        if (channels < 1 || channels > 8)
        {
            error = $"声道数不支持: {channels}";
            return false;
        }
        if (sampleRate < 1000 || sampleRate > 384000)
        {
            error = $"采样率不支持: {sampleRate}";
            return false;
        }

        int bytesPerSample;
        switch (format)
        {
            case 1: // PCM
                if (bitsPerSample != 8 && bitsPerSample != 16 && bitsPerSample != 24 && bitsPerSample != 32)
                {
                    error = $"PCM 位深不支持: {bitsPerSample}";
                    return false;
                }
                bytesPerSample = bitsPerSample / 8;
                break;

            case 3: // IEEE float
                if (bitsPerSample != 32 && bitsPerSample != 64)
                {
                    error = $"浮点位深不支持: {bitsPerSample}";
                    return false;
                }
                bytesPerSample = bitsPerSample / 8;
                break;

            default:
                error = $"WAV 编码格式不支持: 0x{format:X4}（只支持 PCM / IEEE float）";
                return false;
        }

        int frameSize = channels * bytesPerSample;
        if (blockAlign != 0 && blockAlign != frameSize)
        {
            error = $"blockAlign 不一致: {blockAlign} != {frameSize}";
            return false;
        }
        if (frameSize <= 0 || dataSize < frameSize)
        {
            error = "data 块没有完整采样帧";
            return false;
        }

        int frameCount = dataSize / frameSize;
        if (frameCount <= 0)
        {
            error = "采样帧数为 0";
            return false;
        }

        var samples = new float[frameCount * channels];
        int end = dataOffset + frameCount * frameSize;
        int w = 0;

        for (int frame = dataOffset; frame < end; frame += frameSize)
        {
            for (int c = 0; c < channels; c++)
            {
                int p = frame + c * bytesPerSample;
                float v;
                switch (format)
                {
                    case 3 when bitsPerSample == 32:
                        v = BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(p, 4)));
                        break;
                    case 3: // 64-bit float
                        v = (float)BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(p, 8)));
                        break;
                    case 1 when bitsPerSample == 8:
                        v = (bytes[p] - 128) / 128f;
                        break;
                    case 1 when bitsPerSample == 16:
                        v = BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(p, 2)) / 32768f;
                        break;
                    case 1 when bitsPerSample == 24:
                        int raw = bytes[p] | (bytes[p + 1] << 8) | (bytes[p + 2] << 16);
                        if ((raw & 0x800000) != 0) raw |= unchecked((int)0xFF000000);
                        v = raw / 8388608f;
                        break;
                    default: // 32-bit PCM
                        v = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(p, 4)) / 2147483648f;
                        break;
                }

                if (!float.IsFinite(v)) v = 0f;
                samples[w++] = v;
            }
        }

        audio = new DecodedAudio(samples, channels, (int)sampleRate,
            format == 3 ? "WAV/IEEE float" : "WAV/PCM", "built-in WAV");
        return true;
    }

    private static ushort ReadU16(byte[] b, int o) => BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(o, 2));
    private static uint ReadU32(byte[] b, int o) => BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(o, 4));
}
