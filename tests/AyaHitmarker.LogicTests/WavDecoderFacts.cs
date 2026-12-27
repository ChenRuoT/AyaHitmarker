using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;
using AyaHitmarker.Assets;

namespace AyaHitmarker.LogicTests;

internal static class WavDecoderFacts
{
    internal static void Run()
    {
        Assert.Suite("WAV decoder (libsndfile fallback)");

        var pcm16 = BuildWav(1, 1, 44100, 16, Concat(Int16(-32768), Int16(0), Int16(16384), Int16(32767)));
        Assert.True(WavDecoder.TryDecode(pcm16, out var a16, out string e16), "16-bit PCM 能解码" + Err(e16));
        Assert.Equal(1, a16!.Channels, "16-bit 单声道");
        Assert.Equal(44100, a16.Frequency, "16-bit 采样率");
        Assert.Near(-1.0, a16.Samples[0], 1e-6, "16-bit 最小值 = -1");
        Assert.Near(0.0, a16.Samples[1], 1e-6, "16-bit 0 = 0");
        Assert.Near(0.5, a16.Samples[2], 1e-6, "16-bit 16384 = 0.5");
        Assert.Near(32767.0 / 32768.0, a16.Samples[3], 1e-6, "16-bit 最大值");
        Assert.Near(1.0, a16.Peak, 1e-6, "Peak 取绝对值最大");

        var pcm8 = BuildWav(1, 1, 22050, 8, new byte[] { 0, 128, 255 });
        Assert.True(WavDecoder.TryDecode(pcm8, out var a8, out string e8), "8-bit PCM 能解码" + Err(e8));
        Assert.Near(-1.0, a8!.Samples[0], 1e-6, "8-bit 无符号最小值");
        Assert.Near(0.0, a8.Samples[1], 1e-6, "8-bit 中点");
        Assert.Near(127.0 / 128.0, a8.Samples[2], 1e-6, "8-bit 最大值");

        var pcm24 = BuildWav(1, 1, 48000, 24, new byte[]
        {
            0x00, 0x00, 0x80, // -8388608
            0x00, 0x00, 0x00, // 0
            0x00, 0x00, 0x40, // 4194304 = 0.5
        });
        Assert.True(WavDecoder.TryDecode(pcm24, out var a24, out string e24), "24-bit PCM 能解码" + Err(e24));
        Assert.Near(-1.0, a24!.Samples[0], 1e-6, "24-bit 负满幅");
        Assert.Near(0.0, a24.Samples[1], 1e-6, "24-bit 0");
        Assert.Near(0.5, a24.Samples[2], 1e-6, "24-bit 0.5");

        var f32 = BuildWav(3, 2, 48000, 32,
            Concat(F32(-0.5f), F32(0.25f), F32(0.75f), F32(-1.0f)));
        Assert.True(WavDecoder.TryDecode(f32, out var af, out string ef), "32-bit float 双声道能解码" + Err(ef));
        Assert.Equal(2, af!.Channels, "float 双声道");
        Assert.Equal(2, af.FrameCount, "float 帧数");
        Assert.Near(-0.5, af.Samples[0], 1e-6, "float 左声道");
        Assert.Near(0.25, af.Samples[1], 1e-6, "float 右声道");
        Assert.Near(0.75, af.Samples[2], 1e-6, "float 交错第 2 帧左");
        Assert.Near(-1.0, af.Samples[3], 1e-6, "float 交错第 2 帧右");

        var withList = BuildWav(1, 1, 44100, 16, Concat(Int16(100), Int16(-100)), extraChunk: true);
        Assert.True(WavDecoder.TryDecode(withList, out var al, out string el), "带 LIST 块和奇数填充的 WAV 能跳过" + Err(el));
        Assert.Equal(2, al!.Samples.Length, "带额外块时采样数正确");

        Assert.False(WavDecoder.TryDecode(new byte[] { 1, 2, 3 }, out _, out _), "过短数据被拒绝");
        Assert.False(WavDecoder.TryDecode(Encoding.ASCII.GetBytes("RIFFxxxxWAVE"), out _, out _), "只有头没有 fmt 被拒绝");

        var adpcm = BuildWav(2, 1, 44100, 4, new byte[] { 0, 0, 0, 0 });
        Assert.False(WavDecoder.TryDecode(adpcm, out _, out string eAdpcm), "不支持的 ADPCM 被拒绝");
        Assert.True(eAdpcm.Contains("0x0002"), "拒绝信息包含编码格式");
    }

    private static string Err(string error) => string.IsNullOrEmpty(error) ? string.Empty : $"（错误: {error}）";

    private static byte[] Concat(params byte[][] parts)
    {
        int total = 0;
        foreach (var p in parts) total += p.Length;
        var result = new byte[total];
        int offset = 0;
        foreach (var p in parts)
        {
            p.CopyTo(result, offset);
            offset += p.Length;
        }
        return result;
    }

    private static byte[] Int16(params short[] values)
    {
        var bytes = new byte[values.Length * 2];
        for (int i = 0; i < values.Length; i++)
            BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(i * 2, 2), values[i]);
        return bytes;
    }

    private static byte[] F32(params float[] values)
    {
        var bytes = new byte[values.Length * 4];
        for (int i = 0; i < values.Length; i++)
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(i * 4, 4), BitConverter.SingleToInt32Bits(values[i]));
        return bytes;
    }

    private static byte[] BuildWav(int format, int channels, int sampleRate, int bits, byte[] data, bool extraChunk = false)
    {
        int blockAlign = channels * ((bits + 7) / 8);
        int byteRate = sampleRate * blockAlign;

        var chunks = new List<byte[]>();

        var fmt = new byte[16];
        BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(0, 2), (ushort)format);
        BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(2, 2), (ushort)channels);
        BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(4, 4), (uint)sampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(fmt.AsSpan(8, 4), (uint)byteRate);
        BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(12, 2), (ushort)blockAlign);
        BinaryPrimitives.WriteUInt16LittleEndian(fmt.AsSpan(14, 2), (ushort)bits);
        chunks.Add(Chunk("fmt ", fmt));

        if (extraChunk)
            chunks.Add(Chunk("LIST", new byte[] { 1, 2, 3 })); // 奇数长度，后面要补 1 字节

        chunks.Add(Chunk("data", data));

        int bodySize = 4;
        foreach (var c in chunks) bodySize += c.Length;

        var output = new byte[8 + bodySize];
        Encoding.ASCII.GetBytes("RIFF").CopyTo(output, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(4, 4), (uint)(bodySize));
        Encoding.ASCII.GetBytes("WAVE").CopyTo(output, 8);

        int offset = 12;
        foreach (var c in chunks)
        {
            c.CopyTo(output, offset);
            offset += c.Length;
        }
        return output;
    }

    private static byte[] Chunk(string id, byte[] data)
    {
        int padded = (data.Length + 1) & ~1;
        var chunk = new byte[8 + padded];
        Encoding.ASCII.GetBytes(id).CopyTo(chunk, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(chunk.AsSpan(4, 4), (uint)data.Length);
        data.CopyTo(chunk, 8);
        return chunk;
    }
}
