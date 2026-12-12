using System;
using System.Collections.Generic;
using System.Linq;
using Concentus;
using NAudio.Wave;
using SecondMonitor.Agent.Audio;
using Xunit;

namespace SecondMonitor.Agent.Tests;

public class AudioPipelineTests
{
    private const long TicksPerSecond = 1_000_000;

    private static byte[] FloatBytes(params float[] samples)
    {
        var bytes = new byte[samples.Length * 4];
        Buffer.BlockCopy(samples, 0, bytes, 0, bytes.Length);
        return bytes;
    }

    private static float[] Sine(int frames, double hz, int sampleRate, int channels, double phase = 0)
    {
        var data = new float[frames * channels];
        for (int i = 0; i < frames; i++)
        {
            float v = (float)(0.4 * Math.Sin(2 * Math.PI * hz * (i + phase) / sampleRate));
            for (int c = 0; c < channels; c++) data[i * channels + c] = c == 1 ? v * 0.5f : v;
        }
        return data;
    }

    [Fact]
    public void Converter_Float48kStereo_PassesThroughUnchanged()
    {
        var input = new[] { 0.1f, -0.2f, 0.3f, -0.4f, 1.5f, -1.5f };
        var converter = new StereoAudioConverter(48000, 2, AudioSampleFormat.Float32);

        var output = converter.Convert(FloatBytes(input)).ToArray();

        // Fora de [-1, 1] é cortado (o Opus espera amostras normalizadas).
        Assert.Equal(new[] { 0.1f, -0.2f, 0.3f, -0.4f, 1f, -1f }, output);
    }

    [Fact]
    public void Converter_Pcm16Mono_BecomesStereo()
    {
        var input = new byte[4];
        BitConverter.GetBytes((short)16384).CopyTo(input, 0);
        BitConverter.GetBytes((short)-32768).CopyTo(input, 2);
        var converter = new StereoAudioConverter(48000, 1, AudioSampleFormat.Pcm16);

        var output = converter.Convert(input).ToArray();

        Assert.Equal(new[] { 0.5f, 0.5f, -1f, -1f }, output);
    }

    [Fact]
    public void Converter_Pcm24_ReadsSignedSamples()
    {
        // 0x400000 = +0,5 e 0xC00000 = -0,5, little endian.
        var input = new byte[] { 0x00, 0x00, 0x40, 0x00, 0x00, 0xC0 };
        var converter = new StereoAudioConverter(48000, 2, AudioSampleFormat.Pcm24);

        var output = converter.Convert(input).ToArray();

        Assert.Equal(0.5f, output[0], 5);
        Assert.Equal(-0.5f, output[1], 5);
    }

    [Fact]
    public void Converter_FiveOne_MixesCenterAndSurroundIntoStereo()
    {
        // FL, FR, FC, LFE, BL, BR
        var input = FloatBytes(0.1f, 0.2f, 0.4f, 0.9f, 0.1f, 0.3f);
        var converter = new StereoAudioConverter(48000, 6, AudioSampleFormat.Float32);

        var output = converter.Convert(input).ToArray();

        Assert.Equal(0.1f + 0.4f * 0.7071f + 0.1f * 0.7071f, output[0], 4);
        Assert.Equal(0.2f + 0.4f * 0.7071f + 0.3f * 0.7071f, output[1], 4);
    }

    [Fact]
    public void Converter_Quad_MixesEachRearChannelIntoItsOwnSide()
    {
        // Quadrifônico: FL, FR, BL, BR (sem centro).
        var input = FloatBytes(0.1f, 0.2f, 0.4f, 0.0f);
        var converter = new StereoAudioConverter(48000, 4, AudioSampleFormat.Float32);

        var output = converter.Convert(input).ToArray();

        Assert.Equal(0.1f + 0.4f * 0.7071f, output[0], 4);
        Assert.Equal(0.2f, output[1], 4);
    }

    [Fact]
    public void Converter_UsesTheChannelMaskWhenGiven()
    {
        // 4 canais com centro e LFE (FL, FR, FC, LFE): o LFE fica de fora.
        int mask = StereoAudioConverter.SpeakerFrontLeft | StereoAudioConverter.SpeakerFrontRight |
                   StereoAudioConverter.SpeakerFrontCenter | StereoAudioConverter.SpeakerLowFrequency;
        var input = FloatBytes(0.1f, 0.2f, 0.4f, 0.9f);
        var converter = new StereoAudioConverter(48000, 4, AudioSampleFormat.Float32, mask);

        var output = converter.Convert(input).ToArray();

        Assert.Equal(0.1f + 0.4f * 0.7071f, output[0], 4);
        Assert.Equal(0.2f + 0.4f * 0.7071f, output[1], 4);
    }

    [Fact]
    public void ChannelMask_IsReadFromTheExtensibleFormat()
    {
        Assert.Equal(0x3, SystemAudioStreamer.ChannelMask(new WaveFormatExtensible(48000, 32, 2)));
        Assert.Equal(0x3F, SystemAudioStreamer.ChannelMask(new WaveFormatExtensible(48000, 32, 6)));
    }

    [Fact]
    public void Converter_44100_IsResampledTo48000()
    {
        var converter = new StereoAudioConverter(44100, 2, AudioSampleFormat.Float32);
        int inputFrames = 0;
        int outputFrames = 0;
        for (int block = 0; block < 100; block++)
        {
            var samples = Sine(441, 1000, 44100, 2, block * 441);
            inputFrames += 441;
            outputFrames += converter.Convert(FloatBytes(samples)).Length / 2;
        }

        // 1 s de áudio; o resampler segura alguns quadros de latência.
        double expected = inputFrames * 48000.0 / 44100.0;
        Assert.InRange(outputFrames, expected - 120, expected + 2);
    }

    [Fact]
    public void SampleFormat_FromMixFormat()
    {
        Assert.True(SystemAudioStreamer.TryGetSampleFormat(WaveFormat.CreateIeeeFloatWaveFormat(48000, 2), out var f1));
        Assert.Equal(AudioSampleFormat.Float32, f1);
        Assert.True(SystemAudioStreamer.TryGetSampleFormat(new WaveFormat(44100, 16, 2), out var f2));
        Assert.Equal(AudioSampleFormat.Pcm16, f2);
        Assert.True(SystemAudioStreamer.TryGetSampleFormat(new WaveFormatExtensible(48000, 32, 2), out var f3));
        Assert.Equal(AudioSampleFormat.Float32, f3);
        Assert.False(SystemAudioStreamer.TryGetSampleFormat(new WaveFormat(48000, 8, 2), out _));
    }

    private static List<(uint Timestamp, byte[] Packet)> PushBlocks(OpusPacketizer packetizer, int blocks, long startTicks, int blockFrames = 480)
    {
        var packets = new List<(uint, byte[])>();
        for (int b = 0; b < blocks; b++)
        {
            var samples = Sine(blockFrames, 440, 48000, 2, b * blockFrames);
            long now = startTicks + b * blockFrames * TicksPerSecond / 48000;
            packetizer.Push(samples, now, (ts, packet) => packets.Add((ts, packet.ToArray())));
        }
        return packets;
    }

    [Fact]
    public void Packetizer_TenMillisecondBlocks_EmitTwentyMillisecondPacketsWithContinuousTimestamps()
    {
        var packetizer = new OpusPacketizer(initialTimestamp: 1000, ticksPerSecond: TicksPerSecond);

        var packets = PushBlocks(packetizer, blocks: 100, startTicks: 1);

        Assert.Equal(50, packets.Count);
        for (int i = 0; i < packets.Count; i++)
        {
            Assert.Equal((uint)(1000 + i * OpusPacketizer.FrameSamples), packets[i].Timestamp);
            Assert.InRange(packets[i].Packet.Length, 1, OpusPacketizer.MaxPacketBytes);
        }
    }

    [Fact]
    public void Packetizer_PacketsDecodeBackToTheSameTone()
    {
        var packetizer = new OpusPacketizer(ticksPerSecond: TicksPerSecond);
        var packets = PushBlocks(packetizer, blocks: 50, startTicks: 1);

        var decoder = OpusCodecFactory.CreateDecoder(48000, 2);
        var pcm = new float[OpusPacketizer.FrameSamples * 2];
        double energy = 0;
        int decodedFrames = 0;
        foreach (var (_, packet) in packets.Skip(5))
        {
            int frames = decoder.Decode(packet, pcm, OpusPacketizer.FrameSamples, false);
            decodedFrames += frames;
            for (int i = 0; i < frames * 2; i += 2) energy += pcm[i] * pcm[i];
        }

        Assert.Equal(20 * OpusPacketizer.FrameSamples, decodedFrames);
        // Seno de amplitude 0,4: potência média 0,08 no canal esquerdo.
        double meanPower = energy / decodedFrames;
        Assert.InRange(meanPower, 0.06, 0.10);
    }

    [Fact]
    public void Packetizer_PauseAdvancesTimestampByTheSilenceAndDropsTheLeftover()
    {
        var packetizer = new OpusPacketizer(initialTimestamp: 0, ticksPerSecond: TicksPerSecond);
        var before = PushBlocks(packetizer, blocks: 3, startTicks: 1); // 30 ms: 1 pacote + 10 ms de sobra
        Assert.Single(before);
        Assert.Equal((uint)OpusPacketizer.FrameSamples, packetizer.NextTimestamp);

        // Próximo bloco 500 ms depois do último (a placa parou de entregar).
        long lastTicks = 1 + 2 * 480 * TicksPerSecond / 48000;
        long resumeTicks = lastTicks + TicksPerSecond / 2;
        var after = PushBlocks(packetizer, blocks: 2, startTicks: resumeTicks);

        Assert.Single(after);
        // 500 ms = 24000 amostras = 25 quadros pulados; os 10 ms de sobra não
        // entram no pacote novo (ele começa do bloco retomado).
        Assert.Equal((uint)(OpusPacketizer.FrameSamples + 24000), after[0].Timestamp);
    }

    [Fact]
    public void Packetizer_ShortDelayBetweenBlocksIsNotAPause()
    {
        var packetizer = new OpusPacketizer(initialTimestamp: 0, ticksPerSecond: TicksPerSecond);
        var packets = new List<uint>();
        var block = Sine(480, 440, 48000, 2);
        // Blocos com atraso irregular de até 60 ms (thread de áudio atrasada):
        // o áudio é contínuo, os timestamps também.
        long now = 1;
        foreach (int delayMs in new[] { 10, 60, 5, 40, 10, 10 })
        {
            now += delayMs * TicksPerSecond / 1000;
            packetizer.Push(block, now, (ts, _) => packets.Add(ts));
        }

        Assert.Equal(new uint[] { 0, 960, 1920 }, packets);
    }
}
