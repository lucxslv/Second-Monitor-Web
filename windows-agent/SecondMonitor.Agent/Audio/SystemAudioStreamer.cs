using System.Diagnostics;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;

namespace SecondMonitor.Agent.Audio;

/// <summary>
/// Som do PC para o cliente: grava o que toca na saída de som padrão do
/// Windows (WASAPI loopback, uma cópia; o PC continua tocando) e entrega
/// pacotes Opus de 20 ms.
///
/// Captura por evento com buffer de 20 ms: o Windows entrega blocos de 10 ms
/// (medido no Windows 11). No modo por consulta do NAudio padrão os blocos
/// vinham a cada ~60 ms, atraso que somava direto no som do Chromebook.
///
/// Trocar a saída padrão (fone, caixa, HDMI) reabre a captura no dispositivo
/// novo. Sem dispositivo ou com erro, tenta de novo a cada 2 s; o vídeo nunca
/// depende do áudio.
/// </summary>
public sealed class SystemAudioStreamer : IDisposable
{
    private const int BufferMs = 20;
    private const int RetryMs = 2000;
    private const int DeviceChangeDebounceMs = 300;

    private readonly OpusPacketizer.PacketHandler _onPacket;
    private readonly OpusPacketizer _packetizer;
    private readonly object _gate = new();
    private readonly object _pushGate = new();
    private WasapiCapture? _capture;
    private StereoAudioConverter? _converter;
    private MMDeviceEnumerator? _enumerator;
    private DeviceNotifications? _notifications;
    private Timer? _reopenTimer;
    private bool _enabled = true;
    private bool _started;
    private bool _disposed;
    private bool _loggedFailure;

    public SystemAudioStreamer(OpusPacketizer.PacketHandler onPacket, uint initialTimestamp)
    {
        _onPacket = onPacket ?? throw new ArgumentNullException(nameof(onPacket));
        _packetizer = new OpusPacketizer(initialTimestamp);
    }

    public bool IsCapturing
    {
        get { lock (_gate) return _capture is not null; }
    }

    public void Start()
    {
        lock (_gate)
        {
            if (_disposed || _started) return;
            _started = true;
            try
            {
                _enumerator = new MMDeviceEnumerator();
                _notifications = new DeviceNotifications(this);
                _enumerator.RegisterEndpointNotificationCallback(_notifications);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[audio] sem aviso de troca da saída de som: {ex.Message}");
            }
            if (_enabled) OpenCaptureLocked();
        }
    }

    /// <summary>Liga ou desliga o som (o cliente silenciou). Desligado não grava nem codifica.</summary>
    public void SetEnabled(bool enabled)
    {
        lock (_gate)
        {
            if (_disposed || _enabled == enabled) return;
            _enabled = enabled;
            if (!_started) return;
            if (enabled)
            {
                OpenCaptureLocked();
            }
            else
            {
                CloseCaptureLocked();
                _reopenTimer?.Change(Timeout.Infinite, Timeout.Infinite);
            }
            Console.Error.WriteLine(enabled ? "[audio] som ligado pelo cliente" : "[audio] som desligado pelo cliente");
        }
    }

    private void OpenCaptureLocked()
    {
        if (_capture is not null || _disposed) return;

        MMDevice? device = null;
        try
        {
            device = (_enumerator ??= new MMDeviceEnumerator()).GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            bool eventDriven = true;
            WasapiCapture capture;
            AudioSampleFormat sampleFormat;
            while (true)
            {
                capture = new LoopbackCapture(device, eventDriven, BufferMs);
                var mix = capture.WaveFormat;
                if (!TryGetSampleFormat(mix, out sampleFormat))
                {
                    capture.Dispose();
                    throw new NotSupportedException($"formato do mix sem suporte: {mix}");
                }

                int channelMask = mix is WaveFormatExtensible ext ? ChannelMask(ext) : 0;
                _converter = new StereoAudioConverter(mix.SampleRate, mix.Channels, sampleFormat, channelMask);
                capture.DataAvailable += OnDataAvailable;
                capture.RecordingStopped += OnRecordingStopped;
                _capture = capture;
                try
                {
                    // O cliente de áudio é inicializado aqui; o modo por evento
                    // em loopback só falha em Windows antigos.
                    capture.StartRecording();
                    break;
                }
                catch when (eventDriven)
                {
                    capture.DataAvailable -= OnDataAvailable;
                    capture.RecordingStopped -= OnRecordingStopped;
                    _capture = null;
                    capture.Dispose();
                    eventDriven = false;
                }
            }

            var format = capture.WaveFormat;
            _loggedFailure = false;
            Console.Error.WriteLine(
                $"[audio] capturando \"{device.FriendlyName}\": {format.SampleRate} Hz, {format.Channels} canais, " +
                $"{sampleFormat}{(eventDriven ? "" : " (por consulta)")} -> Opus 48 kHz estéreo {_packetizer.Bitrate / 1000} kbps");
        }
        catch (Exception ex)
        {
            if (_capture is not null)
            {
                _capture.DataAvailable -= OnDataAvailable;
                _capture.RecordingStopped -= OnRecordingStopped;
                _capture.Dispose();
                _capture = null;
            }
            if (!_loggedFailure)
            {
                Console.Error.WriteLine($"[audio] sem som do PC por enquanto ({ex.Message}); tentando de novo a cada {RetryMs / 1000} s");
                _loggedFailure = true;
            }
            ScheduleReopenLocked(RetryMs);
        }
        finally
        {
            if (_capture is null) device?.Dispose();
        }
    }

    private void CloseCaptureLocked()
    {
        var capture = _capture;
        if (capture is null) return;
        _capture = null;
        _converter = null;
        capture.DataAvailable -= OnDataAvailable;
        capture.RecordingStopped -= OnRecordingStopped;
        // Dispose espera a thread de captura terminar: nunca nela mesma.
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                capture.StopRecording();
                capture.Dispose();
            }
            catch
            {
                // Dispositivo já removido: nada a liberar além disso.
            }
        });
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        StereoAudioConverter? converter;
        lock (_gate)
        {
            if (!ReferenceEquals(sender, _capture)) return;
            converter = _converter;
        }
        if (converter is null || e.BytesRecorded <= 0) return;

        lock (_pushGate)
        {
            try
            {
                var stereo = converter.Convert(e.Buffer.AsSpan(0, e.BytesRecorded));
                _packetizer.Push(stereo, Stopwatch.GetTimestamp(), _onPacket);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[audio] falha ao codificar um bloco: {ex.Message}");
            }
        }
    }

    private void OnRecordingStopped(object? sender, StoppedEventArgs e)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(sender, _capture)) return;
            Console.Error.WriteLine($"[audio] captura parou{(e.Exception is null ? "" : $": {e.Exception.Message}")}; reabrindo");
            CloseCaptureLocked();
            if (_enabled) ScheduleReopenLocked(RetryMs);
        }
    }

    private void OnDefaultRenderDeviceChanged()
    {
        lock (_gate)
        {
            if (_disposed || !_started || !_enabled) return;
            ScheduleReopenLocked(DeviceChangeDebounceMs, closeFirst: true);
        }
    }

    private bool _closeOnReopen;

    private void ScheduleReopenLocked(int delayMs, bool closeFirst = false)
    {
        if (_disposed) return;
        _closeOnReopen |= closeFirst;
        _reopenTimer ??= new Timer(_ => Reopen(), null, Timeout.Infinite, Timeout.Infinite);
        _reopenTimer.Change(delayMs, Timeout.Infinite);
    }

    private void Reopen()
    {
        lock (_gate)
        {
            if (_disposed || !_enabled) return;
            if (_closeOnReopen)
            {
                _closeOnReopen = false;
                CloseCaptureLocked();
            }
            OpenCaptureLocked();
        }
    }

    // dwChannelMask do WAVEFORMATEXTENSIBLE. O NAudio guarda o campo, mas não
    // o expõe: lido por reflection (campo privado "dwChannelMask").
    private static readonly System.Reflection.FieldInfo? ChannelMaskField =
        typeof(WaveFormatExtensible).GetField("dwChannelMask", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);

    internal static int ChannelMask(WaveFormatExtensible format) =>
        ChannelMaskField?.GetValue(format) is int mask ? mask : 0;

    internal static bool TryGetSampleFormat(WaveFormat format, out AudioSampleFormat sampleFormat)
    {
        bool isFloat = format.Encoding == WaveFormatEncoding.IeeeFloat;
        bool isPcm = format.Encoding == WaveFormatEncoding.Pcm;
        // KSDATAFORMAT_SUBTYPE_IEEE_FLOAT / _PCM (mmreg.h).
        if (format is WaveFormatExtensible extensible)
        {
            isFloat = extensible.SubFormat == new Guid("00000003-0000-0010-8000-00aa00389b71");
            isPcm = extensible.SubFormat == new Guid("00000001-0000-0010-8000-00aa00389b71");
        }

        sampleFormat = AudioSampleFormat.Float32;
        if (isFloat && format.BitsPerSample == 32) return true;
        if (isPcm)
        {
            switch (format.BitsPerSample)
            {
                case 16: sampleFormat = AudioSampleFormat.Pcm16; return true;
                case 24: sampleFormat = AudioSampleFormat.Pcm24; return true;
                case 32: sampleFormat = AudioSampleFormat.Pcm32; return true;
            }
        }
        return false;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _reopenTimer?.Dispose();
            _reopenTimer = null;
            CloseCaptureLocked();
            try
            {
                if (_enumerator is not null && _notifications is not null)
                {
                    _enumerator.UnregisterEndpointNotificationCallback(_notifications);
                }
            }
            catch
            {
                // O enumerador pode já ter perdido a sessão COM no encerramento.
            }
            _enumerator?.Dispose();
            _enumerator = null;
        }
    }

    private sealed class LoopbackCapture : WasapiCapture
    {
        public LoopbackCapture(MMDevice device, bool useEventSync, int bufferMs)
            : base(device, useEventSync, bufferMs)
        {
        }

        protected override AudioClientStreamFlags GetAudioClientStreamFlags() =>
            AudioClientStreamFlags.Loopback | base.GetAudioClientStreamFlags();
    }

    private sealed class DeviceNotifications : IMMNotificationClient
    {
        private readonly SystemAudioStreamer _owner;

        public DeviceNotifications(SystemAudioStreamer owner) => _owner = owner;

        public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
        {
            if (flow == DataFlow.Render && role == Role.Multimedia)
            {
                _owner.OnDefaultRenderDeviceChanged();
            }
        }

        public void OnDeviceStateChanged(string deviceId, DeviceState newState) { }
        public void OnDeviceAdded(string pwstrDeviceId) { }
        public void OnDeviceRemoved(string deviceId) { }
        public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) { }
    }
}
