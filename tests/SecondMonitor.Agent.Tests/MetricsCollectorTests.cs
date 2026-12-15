using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SecondMonitor.Agent.Configuration;
using SecondMonitor.Agent.Networking;
using SecondMonitor.Agent.Session;
using Xunit;

namespace SecondMonitor.Agent.Tests;

public class MetricsCollectorTests
{
    [Fact]
    public async Task EmitSnapshotAsync_ShouldRecordSeparatedStageMetrics_AndPersistToJsonl()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "second-monitor-tests-" + Guid.NewGuid().ToString("N"));
        try
        {
            var options = new AgentOptions { MetricsLogDirectory = tempDir };
            var collector = new PerformanceMetricsCollector(options);

            collector.RecordServerFrame(captureDurationMs: 4.2, encodeDurationMs: 6.8, width: 1280, height: 720);
            collector.RecordServerFrame(captureDurationMs: 5.8, encodeDurationMs: 7.2, width: 1280, height: 720, captureSource: "DISPLAY1 DXGI");

            collector.UpdateClientStats(new ClientMetricsPayload(
                RttMs: 12.5,
                JitterMs: 1.8,
                PacketsLost: 0,
                BitrateKbps: 2450.0,
                FramesDecoded: 60,
                AvgDecodeTimeMs: 2.4,
                RenderedFps: 29.8,
                FramesDropped: 0));

            var snapshot = await collector.EmitSnapshotAsync("sess-metrics-1", CancellationToken.None);

            Assert.Equal("sess-metrics-1", snapshot.SessionId);
            Assert.Equal(1280, snapshot.Width);
            Assert.Equal(720, snapshot.Height);
            Assert.Equal(5.0, snapshot.CaptureDurationMs, precision: 1);
            Assert.Equal(7.0, snapshot.EncodeDurationMs, precision: 1);
            Assert.Equal(12.5, snapshot.RttMs);
            Assert.Equal(1.8, snapshot.JitterMs);
            Assert.Equal(2.4, snapshot.AvgDecodeTimeMs);
            Assert.Equal(29.8, snapshot.RenderedFps);
            Assert.True(snapshot.AgentMemoryMb > 0);

            string expectedFile = Path.Combine(tempDir, "metrics-sess-metrics-1.jsonl");
            Assert.True(File.Exists(expectedFile));

            string[] lines = await File.ReadAllLinesAsync(expectedFile);
            Assert.Single(lines);

            using var doc = JsonDocument.Parse(lines[0]);
            Assert.Equal(12.5, doc.RootElement.GetProperty("rttMs").GetDouble());
            Assert.Equal("DISPLAY1 DXGI", doc.RootElement.GetProperty("captureSource").GetString());
            Assert.False(doc.RootElement.TryGetProperty("oneWayLatencyMs", out _));
            Assert.False(doc.RootElement.TryGetProperty("inputLatencyMs", out _));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task ConcurrentEmitSnapshotAsync_ForSameSession_ShouldSerializeFileWritesWithoutIoException()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "second-monitor-concurrent-" + Guid.NewGuid().ToString("N"));
        try
        {
            var options = new AgentOptions { MetricsLogDirectory = tempDir };
            var collector = new PerformanceMetricsCollector(options);

            var tasks = new Task<StageMetricsSnapshot>[20];
            for (int i = 0; i < tasks.Length; i++)
            {
                collector.RecordServerFrame(4.0, 6.0, 1280, 720);
                tasks[i] = Task.Run(() => collector.EmitSnapshotAsync("sess-concurrent", CancellationToken.None));
            }

            await Task.WhenAll(tasks);

            string expectedFile = Path.Combine(tempDir, "metrics-sess-concurrent.jsonl");
            string[] lines = await File.ReadAllLinesAsync(expectedFile);
            Assert.Equal(20, lines.Length);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
