// SPDX-License-Identifier: AGPL-3.0-or-later
using NAudio.Wave;
using System.Runtime.InteropServices;
using SquadDock.Core.Audio;
using SquadDock.Core.SquadBridge;
using SquadDock.Core.Models;

namespace SquadDock.Windows.Audio;

internal sealed class WindowsPartyAudio : IDisposable
{
    private static readonly WaveFormat Format = new(48000, 16, 1);
    private readonly CaptureGate _capture;
    private readonly object _playbackGate = new();
    private WaveInEvent? _input;
    private WaveOutEvent? _output;
    private BufferedWaveProvider? _buffer;
    private bool _speakerMuted;
    private float _speakerVolume = 1f;
    private volatile bool _live;
    private PartyVoiceRecording? _recording;
    private string? _recordingStartError;
    public bool CanRecord { get { lock (_playbackGate) return CanRecordLocked() && (_recording is null || _recording.IsCompleted); } }
    public bool RecordingActive { get { lock (_playbackGate) return _recording?.IsActive == true; } }
    // Include pending recording finalization and a held capture device even
    // if callbacks have stopped; not just the visible recording/capture icons.
    internal bool UpdateAudioIdle { get { lock (_playbackGate) return !_live && !_capture.Active &&
        _input is null && _output is null && (_recording is null || _recording.IsCompleted); } }
    public string RecordingStatus
    {
        get
        {
            lock (_playbackGate)
            {
                if (_recordingStartError is not null) return _recordingStartError;
                if (_recording is null) return "Recording is off. Incoming party voice only; microphone is not recorded.";
                if (_recording.IsActive) return "Recording incoming party voice locally…";
                if (!_recording.IsCompleted) return "Finalizing recording…";
                if (_recording.Error is string error) return error + " File: " + _recording.FilePath;
                return _recording.IsFinalized ? "Saved: " + _recording.FilePath : "Recording could not be finalized.";
            }
        }
    }
    private bool CanRecordLocked() => _live && !_speakerMuted && _speakerVolume > 0 && _buffer is not null && _output?.PlaybackState == PlaybackState.Playing;
    public bool StartRecording(string documentsPath, bool consentConfirmed)
    {
        lock (_playbackGate)
        {
            if (!consentConfirmed || !CanRecordLocked() || (_recording is not null && !_recording.IsCompleted)) return false;
            _recording = PartyVoiceRecording.TryStart(documentsPath, DateTimeOffset.Now, consentConfirmed, out _recordingStartError);
            return _recording is not null;
        }
    }
    private void RequestStopRecording(string? error = null)
    { lock (_playbackGate) _recording?.RequestStop(error); }
    public void StopRecording()
    {
        PartyVoiceRecording? recording;
        lock (_playbackGate) { recording = _recording; recording?.RequestStop(); }
        recording?.Finish();
    }
    public bool Capturing => _capture.Active;
    public bool SpeakerOn { get { lock (_playbackGate) return _output is not null; } }
    public bool SpeakerMuted => _speakerMuted;
    public WindowsPartyAudio(ISquadBridge bridge) => _capture = new CaptureGate(bridge);
    public void SetLive(bool live)
    {
        _live = live; _capture.SetLive(live);
        if (!live) { StopRecording(); StopMic(); StopSpeaker(); }
        else if (_input is not null && !_capture.Active) StopMic();
    }
    public bool StartMic(int device)
    {
        if (!_live || _input is not null || !_capture.Start()) return false;
        try
        {
            var input = new WaveInEvent { DeviceNumber = device, WaveFormat = Format, BufferMilliseconds = 20, NumberOfBuffers = 4 };
            _input = input;
            input.DataAvailable += (_, e) => _capture.Feed(e.Buffer.AsSpan(0, e.BytesRecorded));
            input.RecordingStopped += (_, e) =>
            {
                _capture.Stop();
                if (e.Exception is not null) RequestStopRecording("Recording stopped after a microphone device error.");
            };
            input.StartRecording(); return true;
        }
        catch (Exception) { StopMic(); return false; }
    }
    public void SendTestSilence() => _capture.SendSilence();
    public void StopMic()
    {
        _capture.Stop();
        WaveInEvent? input = _input; _input = null;
        if (input is null) return;
        try { input.StopRecording(); } catch (Exception) { }
        try { input.Dispose(); } catch (Exception) { }
    }
    public bool StartSpeaker(int device)
    {
        if (!_live) return false;
        lock (_playbackGate)
        {
            if (_output is not null) return true;
            try
            {
                _buffer = new BufferedWaveProvider(Format) { BufferDuration = TimeSpan.FromMilliseconds(500), DiscardOnBufferOverflow = true };
                _output = new WaveOutEvent { DeviceNumber = device, DesiredLatency = 100, NumberOfBuffers = 3 };
                WaveOutEvent openedOutput = _output;
                openedOutput.PlaybackStopped += (_, e) =>
                {
                    lock (_playbackGate)
                    {
                        if (ReferenceEquals(_output, openedOutput))
                            _recording?.RequestStop(e.Exception is null ? null : "Recording stopped after a speaker device error.");
                    }
                };
                _output.Init(_buffer); _output.Volume = _speakerMuted ? 0f : _speakerVolume; _output.Play(); return true;
            }
            catch (Exception) { StopSpeaker(); return false; }
        }
    }
    public void FeedPlayback(ReadOnlyMemory<short> samples)
    {
        lock (_playbackGate)
        {
            if (!_live || _speakerMuted || _buffer is null || samples.IsEmpty || samples.Length > 24000) return;
            try
            {
                byte[] bytes = MemoryMarshal.AsBytes(samples.Span).ToArray();
                _buffer.AddSamples(bytes, 0, bytes.Length);
                // The exact incoming PCM submitted to the existing audible playback path (pre-volume gain),
                // never a mic or a system loopback. The bounded writer never waits for disk here.
                if (CanRecordLocked()) _recording?.TryAppend(bytes);
            }
            catch (Exception) { _recording?.RequestStop("Recording stopped after playback failed."); }
        }
    }
    public bool StartUnmutedSpeaker(int device)
    {
        if (!_live) return false;
        lock (_playbackGate)
        {
            _speakerMuted = false;
            if (_output is not null) { try { _output.Volume = _speakerVolume; } catch (Exception) { StopSpeaker(); } }
            return StartSpeaker(device);
        }
    }
    public void SetSpeakerVolume(double percentage)
    {
        if (!double.IsFinite(percentage)) return;
        lock (_playbackGate)
        {
            _speakerVolume = (float)(Math.Clamp(percentage, 0, 100) / 100);
            if (_speakerVolume == 0f) _recording?.RequestStop();
            try { if (_output is not null) _output.Volume = _speakerMuted ? 0f : _speakerVolume; }
            catch (Exception) { StopSpeaker(); }
        }
    }
    public void ToggleSpeakerMute()
    {
        lock (_playbackGate)
        {
            _speakerMuted = !_speakerMuted;
            if (_speakerMuted) _recording?.RequestStop();
            try { _buffer?.ClearBuffer(); if (_output is not null) _output.Volume = _speakerMuted ? 0f : _speakerVolume; } catch (Exception) { StopSpeaker(); }
        }
    }
    public void StopSpeaker()
    {
        lock (_playbackGate)
        {
            _recording?.RequestStop();
            WaveOutEvent? output = _output; _output = null; _buffer = null;
            if (output is null) return;
            try { output.Stop(); } catch (Exception) { }
            try { output.Dispose(); } catch (Exception) { }
        }
    }
    public static async Task<double> TestMicrophoneAsync(int device)
    {
        // Local-only peak meter: samples are never stored or sent to the bridge.
        int peak = 0;
        using var input = new WaveInEvent { DeviceNumber = device, WaveFormat = Format, BufferMilliseconds = 20 };
        input.DataAvailable += (_, e) =>
        {
            for (int i = 0; i + 1 < e.BytesRecorded; i += 2)
            {
                int sample = Math.Abs((int)System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(e.Buffer.AsSpan(i, 2)));
                if (sample > peak) peak = sample;
            }
        };
        input.StartRecording();
        try { await Task.Delay(TimeSpan.FromSeconds(3)); }
        finally { input.StopRecording(); }
        return peak * 100.0 / 32768.0;
    }
    public static async Task TestToneAsync(int device)
    {
        // A short synthetic sine wave, local only; no music and no bridge output.
        byte[] pcm = new byte[48000];
        for (int i = 0; i < pcm.Length / 2; i++)
        {
            short sample = (short)(Math.Sin(2 * Math.PI * 440 * i / 48000.0) * 4000);
            System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 2), sample);
        }
        var buffer = new BufferedWaveProvider(Format); buffer.AddSamples(pcm, 0, pcm.Length);
        using var output = new WaveOutEvent { DeviceNumber = device }; output.Init(buffer); output.Play();
        try { await Task.Delay(700); } finally { output.Stop(); }
    }
    public void Dispose() { SetLive(false); }

    [DllImport("winmm.dll")] private static extern uint waveInGetNumDevs();
    [DllImport("winmm.dll")] private static extern uint waveOutGetNumDevs();
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WaveInCaps { public ushort Manufacturer, Product; public uint Version; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name; public uint Formats; public ushort Channels, Reserved; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WaveOutCaps { public ushort Manufacturer, Product; public uint Version; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name; public uint Formats; public ushort Channels, Reserved; public uint Support; }
    [DllImport("winmm.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern uint waveInGetDevCapsW(UIntPtr id, out WaveInCaps caps, uint size);
    [DllImport("winmm.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern uint waveOutGetDevCapsW(UIntPtr id, out WaveOutCaps caps, uint size);
    public static IReadOnlyList<AudioDeviceInfo> Devices(bool input)
    {
        var devices = new List<AudioDeviceInfo> { new(-1, "System default", true) };
        try
        {
            uint count = input ? waveInGetNumDevs() : waveOutGetNumDevs();
            for (int i = 0; i < Math.Min(count, 100u); i++)
            {
                string? name = null;
                if (input && waveInGetDevCapsW((UIntPtr)(uint)i, out WaveInCaps inCaps, (uint)Marshal.SizeOf<WaveInCaps>()) == 0) name = inCaps.Name;
                if (!input && waveOutGetDevCapsW((UIntPtr)(uint)i, out WaveOutCaps outCaps, (uint)Marshal.SizeOf<WaveOutCaps>()) == 0) name = outCaps.Name;
                devices.Add(new(i, string.IsNullOrWhiteSpace(name) ? (input ? "Microphone " : "Speaker ") + (i + 1) : name, false));
            }
        }
        catch (Exception) { }
        return devices;
    }
}
