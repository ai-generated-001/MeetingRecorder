using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using MeetingRecorder.Models;

namespace MeetingRecorder.Services;

public class WasapiRecorder : IAudioRecorder
{
    private const int Mp3BitRate = 192000;

    private readonly AppSettings? _settings;
    private readonly IAudioDeviceService? _audioDeviceService;
    private WasapiLoopbackCapture? _loopbackCapture;
    private WasapiCapture? _micCapture;
    private WaveFileWriter? _waveWriter;
    private OutputFormat _outputFormat;
    private string? _currentFilePath;
    private string? _tempWavPath;
    private string? _activeMicrophoneDeviceId;
    
    private BufferedWaveProvider? _loopbackBuffer;
    private BufferedWaveProvider? _micBuffer;
    private MixingSampleProvider? _mixer;
    
    private readonly object _stateLock = new();
    private readonly object _micLock = new();
    private readonly object _loopbackResamplerLock = new();
    private readonly object _micResamplerLock = new();

    private volatile bool _isRecording;
    private Task? _recordingTask;
    private CancellationTokenSource? _cts;

    private long _recordingStartTicks;
    private long _lastMicAudioTicks;
    private volatile bool _hasReportedMicSilence;

    private PersistentResampler? _loopbackResampler;
    private PersistentResampler? _micResampler;
    private EventHandler<WaveInEventArgs>? _loopbackDataHandler;
    private EventHandler<WaveInEventArgs>? _micDataHandler;
    private EventHandler<StoppedEventArgs>? _micStoppedHandler;

    private WaveFormat? _mixFormat;

    public bool IsRecording => _isRecording;

    public event EventHandler<string>? MicrophoneWarning;
    public event EventHandler? MicrophoneRestored;

    public WasapiRecorder(AppSettings? settings = null, IAudioDeviceService? audioDeviceService = null)
    {
        _settings = settings;
        _audioDeviceService = audioDeviceService;
    }

    public void Start(string filePath, OutputFormat format = OutputFormat.Mp3)
    {
        lock (_stateLock)
        {
            if (_isRecording) return;

            _outputFormat = format;
            _currentFilePath = filePath;
            var directory = Path.GetDirectoryName(filePath);
            if (directory != null && !Directory.Exists(directory))
            {
                Directory.CreateDirectory(directory);
            }

            // Common format for mixing: 44.1kHz, Stereo, 32-bit float
            var mixFormat = WaveFormat.CreateIeeeFloatWaveFormat(44100, 2);
            _mixFormat = mixFormat;

            try
            {
                _loopbackCapture = new WasapiLoopbackCapture();
                lock (_micLock)
                {
                    _micCapture = CreateMicCapture(_activeMicrophoneDeviceId ?? _settings?.MicrophoneDeviceId);
                }

                Debug.WriteLine($"[WasapiRecorder] Loopback format: {_loopbackCapture.WaveFormat.SampleRate}Hz, {_loopbackCapture.WaveFormat.Channels}ch, {_loopbackCapture.WaveFormat.BitsPerSample}bit");
                Debug.WriteLine($"[WasapiRecorder] Mic format: {_micCapture.WaveFormat.SampleRate}Hz, {_micCapture.WaveFormat.Channels}ch, {_micCapture.WaveFormat.BitsPerSample}bit");

                _loopbackBuffer = new BufferedWaveProvider(mixFormat) { DiscardOnBufferOverflow = true };
                _micBuffer = new BufferedWaveProvider(mixFormat) { DiscardOnBufferOverflow = true };

                var loopbackCapture = _loopbackCapture;
                _loopbackDataHandler = (s, e) =>
                {
                    if (e.BytesRecorded > 0)
                    {
                        byte[] resampled;
                        lock (_loopbackResamplerLock)
                        {
                            resampled = ResampleWithPersistent(ref _loopbackResampler, e.Buffer, e.BytesRecorded, loopbackCapture.WaveFormat, mixFormat);
                        }
                        if (resampled.Length > 0)
                        {
                            _loopbackBuffer?.AddSamples(resampled, 0, resampled.Length);
                        }
                    }
                };
                _loopbackCapture.DataAvailable += _loopbackDataHandler;

                AttachMicCaptureHandlers(_micCapture, mixFormat);

                _mixer = new MixingSampleProvider(new[] { _loopbackBuffer.ToSampleProvider(), _micBuffer.ToSampleProvider() });

                var pcmFormat = new WaveFormat(44100, 16, 2);
                if (_outputFormat == OutputFormat.Mp3)
                {
                    // Record 16-bit PCM to a temporary WAV file, then encode to MP3 via Media Foundation on stop.
                    _tempWavPath = $"{_currentFilePath}.recording.wav";
                    _waveWriter = new WaveFileWriter(_tempWavPath, pcmFormat);
                }
                else
                {
                    _tempWavPath = null;
                    _waveWriter = new WaveFileWriter(_currentFilePath, mixFormat);
                }

                var nowTicks = DateTime.UtcNow.Ticks;
                Interlocked.Exchange(ref _recordingStartTicks, nowTicks);
                Interlocked.Exchange(ref _lastMicAudioTicks, nowTicks);
                _hasReportedMicSilence = false;
                _cts = new CancellationTokenSource();
                _isRecording = true;

                _loopbackCapture.StartRecording();
                lock (_micLock)
                {
                    _micCapture.StartRecording();
                }

                var token = _cts.Token;
                _recordingTask = Task.Run(() => RecordLoop(token));
            }
            catch
            {
                _isRecording = false;
                CleanupResources();
                throw;
            }
        }
    }

    private void AttachMicCaptureHandlers(WasapiCapture capture, WaveFormat mixFormat)
    {
        EventHandler<WaveInEventArgs> dataHandler = (s, e) =>
        {
            if (e.BytesRecorded > 0)
            {
                float peak = CalculatePeak(e.Buffer, e.BytesRecorded, capture.WaveFormat);
                if (peak > 0.001f) // above -60dB noise threshold
                {
                    Interlocked.Exchange(ref _lastMicAudioTicks, DateTime.UtcNow.Ticks);
                    if (_hasReportedMicSilence)
                    {
                        _hasReportedMicSilence = false;
                        MicrophoneRestored?.Invoke(this, EventArgs.Empty);
                    }
                }

                byte[] resampled;
                lock (_micResamplerLock)
                {
                    resampled = ResampleWithPersistent(ref _micResampler, e.Buffer, e.BytesRecorded, capture.WaveFormat, mixFormat);
                }
                if (resampled.Length > 0)
                {
                    _micBuffer?.AddSamples(resampled, 0, resampled.Length);
                }
            }
        };

        EventHandler<StoppedEventArgs> stoppedHandler = (s, e) =>
        {
            if (e.Exception != null && _isRecording)
            {
                Debug.WriteLine($"[WasapiRecorder] Mic capture stopped with exception: {e.Exception.Message}");
                MicrophoneWarning?.Invoke(this, Resources.MicrophoneDisconnectedWarning);
                Task.Run(() => SwitchMicrophoneInternal("", persistSelection: false));
            }
        };

        _micDataHandler = dataHandler;
        _micStoppedHandler = stoppedHandler;
        capture.DataAvailable += dataHandler;
        capture.RecordingStopped += stoppedHandler;
    }

    public bool SwitchMicrophone(string? deviceId)
    {
        return SwitchMicrophoneInternal(deviceId, persistSelection: true);
    }

    private bool SwitchMicrophoneInternal(string? deviceId, bool persistSelection)
    {
        if (persistSelection)
        {
            _activeMicrophoneDeviceId = deviceId;
            if (_settings != null && deviceId != null && _settings.RememberMicrophoneDevice)
            {
                lock (_settings.SyncRoot)
                {
                    _settings.MicrophoneDeviceId = deviceId;
                }
            }
        }

        if (!_isRecording || _mixFormat == null)
        {
            return true;
        }

        lock (_micLock)
        {
            WasapiCapture? newMic = null;
            try
            {
                var oldMic = _micCapture;
                var oldDataHandler = _micDataHandler;
                var oldStoppedHandler = _micStoppedHandler;

                newMic = CreateMicCapture(deviceId);
                AttachMicCaptureHandlers(newMic, _mixFormat);
                newMic.StartRecording();

                _micCapture = newMic;
                newMic = null;

                lock (_micResamplerLock)
                {
                    _micResampler?.Dispose();
                    _micResampler = null;
                }

                if (oldMic != null)
                {
                    if (oldDataHandler != null) oldMic.DataAvailable -= oldDataHandler;
                    if (oldStoppedHandler != null) oldMic.RecordingStopped -= oldStoppedHandler;
                    try
                    {
                        oldMic.StopRecording();
                        oldMic.Dispose();
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"[WasapiRecorder] Error stopping/disposing previous mic: {ex.Message}");
                    }
                }

                Interlocked.Exchange(ref _lastMicAudioTicks, DateTime.UtcNow.Ticks);
                _hasReportedMicSilence = false;
                Debug.WriteLine($"[WasapiRecorder] Switched microphone to: {deviceId}");
                return true;
            }
            catch (Exception ex)
            {
                newMic?.Dispose();
                Debug.WriteLine($"[WasapiRecorder] Failed to switch microphone: {ex.Message}");
                return false;
            }
        }
    }

    private WasapiCapture CreateMicCapture(string? targetDeviceId = null)
    {
        targetDeviceId ??= _activeMicrophoneDeviceId ?? _settings?.MicrophoneDeviceId;

        try
        {
            using var enumerator = new MMDeviceEnumerator();

            if (!string.IsNullOrWhiteSpace(targetDeviceId))
            {
                try
                {
                    var device = enumerator.GetDevice(targetDeviceId);
                    if (device != null && device.State == DeviceState.Active)
                    {
                        Debug.WriteLine($"[WasapiRecorder] Using configured microphone: {device.FriendlyName} ({device.ID})");
                        return new WasapiCapture(device);
                    }
                    device?.Dispose();
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[WasapiRecorder] Failed to open configured mic {targetDeviceId}: {ex.Message}. Falling back to default.");
                }
            }

            var serviceDefaultId = _audioDeviceService?.GetDefaultMicrophoneId();
            if (!string.IsNullOrWhiteSpace(serviceDefaultId))
            {
                try
                {
                    var defaultDevice = enumerator.GetDevice(serviceDefaultId);
                    if (defaultDevice != null && defaultDevice.State == DeviceState.Active)
                    {
                        Debug.WriteLine($"[WasapiRecorder] Using audio service default microphone: {defaultDevice.FriendlyName} ({defaultDevice.ID})");
                        return new WasapiCapture(defaultDevice);
                    }
                    defaultDevice?.Dispose();
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[WasapiRecorder] Failed to open service default mic {serviceDefaultId}: {ex.Message}");
                }
            }

            foreach (var role in new[] { Role.Console, Role.Multimedia, Role.Communications })
            {
                try
                {
                    var defaultMic = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, role);
                    if (defaultMic != null)
                    {
                        if (defaultMic.State == DeviceState.Active)
                        {
                            Debug.WriteLine($"[WasapiRecorder] Using default {role} microphone: {defaultMic.FriendlyName}");
                            return new WasapiCapture(defaultMic);
                        }
                        defaultMic.Dispose();
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[WasapiRecorder] Failed to query default {role} endpoint: {ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[WasapiRecorder] Error enumerating audio devices: {ex.Message}");
        }

        Debug.WriteLine("[WasapiRecorder] Falling back to default WasapiCapture()");
        return new WasapiCapture();
    }

    private static byte[] ResampleWithPersistent(
        ref PersistentResampler? resampler,
        byte[] buffer,
        int length,
        WaveFormat inputFormat,
        WaveFormat outputFormat)
    {
        if (inputFormat.Equals(outputFormat))
        {
            byte[] result = new byte[length];
            Array.Copy(buffer, result, length);
            return result;
        }

        try
        {
            if (resampler == null || !resampler.Matches(inputFormat, outputFormat))
            {
                resampler?.Dispose();
                resampler = new PersistentResampler(inputFormat, outputFormat);
            }

            return resampler.Process(buffer, length);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[WasapiRecorder] Resampling failed for format {inputFormat} -> {outputFormat}: {ex.Message}");
            resampler?.Dispose();
            resampler = null;
            return Array.Empty<byte>();
        }
    }

    private sealed class PersistentResampler : IDisposable
    {
        private readonly WaveFormat _inputFormat;
        private readonly WaveFormat _outputFormat;
        private readonly BufferedWaveProvider _inputBuffer;
        private readonly MediaFoundationResampler _resampler;
        private byte[] _scratch;

        public PersistentResampler(WaveFormat inputFormat, WaveFormat outputFormat)
        {
            _inputFormat = inputFormat;
            _outputFormat = outputFormat;
            _inputBuffer = new BufferedWaveProvider(inputFormat)
            {
                ReadFully = false,
                DiscardOnBufferOverflow = true
            };
            _resampler = new MediaFoundationResampler(_inputBuffer, outputFormat);
            _scratch = new byte[Math.Max(4096, outputFormat.AverageBytesPerSecond / 10)];
        }

        public bool Matches(WaveFormat inputFormat, WaveFormat outputFormat)
        {
            return _inputFormat.Equals(inputFormat) && _outputFormat.Equals(outputFormat);
        }

        public byte[] Process(byte[] buffer, int length)
        {
            _inputBuffer.AddSamples(buffer, 0, length);

            double ratio = _inputFormat.AverageBytesPerSecond > 0
                ? (double)_outputFormat.AverageBytesPerSecond / _inputFormat.AverageBytesPerSecond
                : 4.0;
            int estimatedBytes = Math.Max(4096, (int)Math.Ceiling(length * ratio * 1.5) + _outputFormat.BlockAlign * 16);
            if (_scratch.Length < estimatedBytes)
            {
                _scratch = new byte[estimatedBytes];
            }

            int totalRead = 0;
            while (true)
            {
                int remaining = _scratch.Length - totalRead;
                if (remaining < _outputFormat.BlockAlign)
                {
                    Array.Resize(ref _scratch, _scratch.Length * 2);
                    remaining = _scratch.Length - totalRead;
                }

                int read = _resampler.Read(_scratch.AsSpan(totalRead, remaining));
                if (read <= 0)
                {
                    break;
                }
                totalRead += read;
            }

            if (totalRead == 0)
            {
                return Array.Empty<byte>();
            }

            byte[] final = new byte[totalRead];
            Array.Copy(_scratch, final, totalRead);
            return final;
        }

        public void Dispose()
        {
            _resampler.Dispose();
        }
    }

    internal static float CalculatePeak(byte[] buffer, int bytesRecorded, WaveFormat format)
    {
        if (bytesRecorded <= 0 || buffer == null) return 0f;

        float max = 0f;
        try
        {
            if (format.Encoding == WaveFormatEncoding.IeeeFloat)
            {
                int sampleCount = Math.Min(bytesRecorded / 4, buffer.Length / 4);
                for (int i = 0; i < sampleCount; i++)
                {
                    float sample = Math.Abs(BitConverter.ToSingle(buffer, i * 4));
                    if (sample > max) max = sample;
                }
            }
            else if (format.BitsPerSample == 16)
            {
                int sampleCount = Math.Min(bytesRecorded / 2, buffer.Length / 2);
                for (int i = 0; i < sampleCount; i++)
                {
                    short sample = BitConverter.ToInt16(buffer, i * 2);
                    float norm = Math.Abs(sample / 32768f);
                    if (norm > max) max = norm;
                }
            }
            else if (format.BitsPerSample == 24)
            {
                int sampleCount = Math.Min(bytesRecorded / 3, buffer.Length / 3);
                for (int i = 0; i < sampleCount; i++)
                {
                    int sample24 = (buffer[i * 3 + 0]) | (buffer[i * 3 + 1] << 8) | ((sbyte)buffer[i * 3 + 2] << 16);
                    float norm = Math.Abs(sample24 / 8388608f);
                    if (norm > max) max = norm;
                }
            }
            else if (format.BitsPerSample == 32)
            {
                int sampleCount = Math.Min(bytesRecorded / 4, buffer.Length / 4);
                for (int i = 0; i < sampleCount; i++)
                {
                    int sample32 = BitConverter.ToInt32(buffer, i * 4);
                    float norm = Math.Abs(sample32 / 2147483648f);
                    if (norm > max) max = norm;
                }
            }
        }
        catch
        {
            // Ignore format parsing exceptions and return default
        }
        return max;
    }

    private void RecordLoop(CancellationToken token)
    {
        // 20ms chunks at 44100Hz stereo = 44100 * 2 * 0.02 = 1764 samples
        const int ChunkMs = 20;
        const int SampleRate = 44100;
        const int Channels = 2;
        int chunkSamples = SampleRate * Channels * ChunkMs / 1000;
        float[] buffer = new float[chunkSamples];
        // PCM16 byte buffer used for MP3 encoding
        byte[] pcmBuffer = new byte[chunkSamples * 2];
        long lastSilenceCheckTick = Environment.TickCount64;

        while (!token.IsCancellationRequested && _isRecording)
        {
            long loopStart = Environment.TickCount64;

            // Check for prolonged mic silence every ~1000ms
            if (loopStart - lastSilenceCheckTick >= 1000)
            {
                lastSilenceCheckTick = loopStart;
                var startTime = new DateTime(Interlocked.Read(ref _recordingStartTicks), DateTimeKind.Utc);
                var lastMicTime = new DateTime(Interlocked.Read(ref _lastMicAudioTicks), DateTimeKind.Utc);
                if ((DateTime.UtcNow - startTime).TotalSeconds >= 5)
                {
                    if ((DateTime.UtcNow - lastMicTime).TotalSeconds >= 5 && !_hasReportedMicSilence)
                    {
                        _hasReportedMicSilence = true;
                        MicrophoneWarning?.Invoke(this, Resources.MicrophoneSilentWarning);
                    }
                }
            }

            if ((_loopbackBuffer?.BufferedBytes ?? 0) == 0 && (_micBuffer?.BufferedBytes ?? 0) == 0)
            {
                Thread.Sleep(ChunkMs);
                continue;
            }

            int samplesRead = _mixer!.Read(buffer.AsSpan());
            if (samplesRead > 0)
            {
                if (_outputFormat == OutputFormat.Mp3)
                {
                    // Convert float samples to 16-bit PCM
                    for (int i = 0; i < samplesRead; i++)
                    {
                        short s = (short)Math.Clamp((int)(buffer[i] * 32767f), short.MinValue, short.MaxValue);
                        pcmBuffer[i * 2] = (byte)(s & 0xFF);
                        pcmBuffer[i * 2 + 1] = (byte)(s >> 8);
                    }
                    _waveWriter!.Write(pcmBuffer, 0, samplesRead * 2);
                }
                else
                {
                    _waveWriter!.WriteSamples(buffer, 0, samplesRead);
                }
            }

            int elapsedMs = (int)(Environment.TickCount64 - loopStart);
            int sleepMs = ChunkMs - elapsedMs;
            if (sleepMs > 0)
                Thread.Sleep(sleepMs);
        }
    }

    public void Stop()
    {
        lock (_stateLock)
        {
            if (!_isRecording) return;

            _isRecording = false;
            try
            {
                _cts?.Cancel();
            }
            catch (ObjectDisposedException) { }

            try
            {
                _recordingTask?.Wait();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[WasapiRecorder] Recording loop exited with error: {ex}");
            }
            finally
            {
                _recordingTask = null;
                CleanupResources();
            }
        }
    }

    private void CleanupResources()
    {
        if (_loopbackCapture != null)
        {
            if (_loopbackDataHandler != null)
            {
                _loopbackCapture.DataAvailable -= _loopbackDataHandler;
                _loopbackDataHandler = null;
            }
            try { _loopbackCapture.StopRecording(); } catch (Exception ex) { Debug.WriteLine($"[WasapiRecorder] Error stopping loopback: {ex.Message}"); }
            try { _loopbackCapture.Dispose(); } catch (Exception ex) { Debug.WriteLine($"[WasapiRecorder] Error disposing loopback: {ex.Message}"); }
            _loopbackCapture = null;
        }

        lock (_micLock)
        {
            if (_micCapture != null)
            {
                if (_micDataHandler != null)
                {
                    _micCapture.DataAvailable -= _micDataHandler;
                    _micDataHandler = null;
                }
                if (_micStoppedHandler != null)
                {
                    _micCapture.RecordingStopped -= _micStoppedHandler;
                    _micStoppedHandler = null;
                }
                try { _micCapture.StopRecording(); } catch (Exception ex) { Debug.WriteLine($"[WasapiRecorder] Error stopping mic: {ex.Message}"); }
                try { _micCapture.Dispose(); } catch (Exception ex) { Debug.WriteLine($"[WasapiRecorder] Error disposing mic: {ex.Message}"); }
                _micCapture = null;
            }
        }

        lock (_loopbackResamplerLock)
        {
            _loopbackResampler?.Dispose();
            _loopbackResampler = null;
        }

        lock (_micResamplerLock)
        {
            _micResampler?.Dispose();
            _micResampler = null;
        }

        try { _waveWriter?.Dispose(); } catch (Exception ex) { Debug.WriteLine($"[WasapiRecorder] Error disposing wave writer: {ex.Message}"); }
        _waveWriter = null;

        var tempWavPath = _tempWavPath;
        var outputPath = _currentFilePath;
        _tempWavPath = null;

        if (_outputFormat == OutputFormat.Mp3 && tempWavPath != null && outputPath != null && File.Exists(tempWavPath))
        {
            try
            {
                using (var reader = new WaveFileReader(tempWavPath))
                {
                    MediaFoundationEncoder.EncodeToMp3(reader, outputPath, Mp3BitRate);
                }
                File.Delete(tempWavPath);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[WasapiRecorder] Error encoding MP3 via Media Foundation (temp WAV retained at {tempWavPath}): {ex.Message}");
            }
        }

        _cts?.Dispose();
        _cts = null;
    }

    public void Dispose()
    {
        Stop();
    }
}
