using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Wcc.App.Services;

public interface IWccAnimationAudioPlayer : IDisposable
{
    bool? HasPlayingVoices => null;
    bool TryPlay(string absolutePath, out string? reason);
    bool TryPlayFromTrack(string absolutePath, string track, out string? reason) => TryPlay(absolutePath, out reason);
    void StopTrack(string track) { }
    bool TryGetDurationMs(string absolutePath, out double durationMs) { durationMs = 0; return false; }
    void Stop();
}

/// <summary>
/// Optional preview-only audio through the selected installation's SDL3_mixer.
/// No library is downloaded/copied, no file association/player is launched, and
/// no playback grants resource or persistence authority. Create/use/dispose on
/// the UI thread; Stop may be called from a cancellation thread.
/// </summary>
public sealed class WccAnimationAudioPlayer(string? installationPath) : IWccAnimationAudioPlayer
{
    public const long MaximumInputBytes = 16 * 1024 * 1024;
    private readonly object _gate = new();
    private readonly int _ownerThread = Environment.CurrentManagedThreadId;
    private NativePlayer? _native;
    private string? _unavailable;
    private bool _attempted;
    private bool _disposed;

    public bool? HasPlayingVoices
    {
        get
        {
            lock (_gate)
            {
                if (Environment.CurrentManagedThreadId != _ownerThread) return null;
                return !_disposed && _native?.HasPlayingVoices == true;
            }
        }
    }

    public bool TryPlay(string absolutePath, out string? reason) => TryPlayFromTrack(absolutePath, "", out reason);
    public bool TryPlayFromTrack(string absolutePath, string track, out string? reason)
    {
        lock (_gate)
        {
            reason = null;
            if (_disposed) { reason = "Animation audio preview is closed."; return false; }
            if (Environment.CurrentManagedThreadId != _ownerThread)
            { reason = "Animation audio preview must start on the editor thread."; return false; }
            try
            {
                if (string.IsNullOrWhiteSpace(absolutePath) || !Path.IsPathFullyQualified(absolutePath))
                { reason = "The animation sound has no resolved absolute file."; return false; }
                var path = Path.GetFullPath(absolutePath);
                var file = new FileInfo(path);
                if (!file.Exists || file.Length <= 0 || file.Length > MaximumInputBytes)
                { reason = "Choose an available sound smaller than 16 MiB."; return false; }
                if (!_attempted)
                {
                    _attempted = true;
                    _native = NativePlayer.TryCreate(installationPath, out _unavailable);
                }
                if (_native is null) { reason = _unavailable ?? "SDL3_mixer audio is unavailable for this installation."; return false; }
                return _native.TryPlay(path, track, out reason);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or
                DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
            { reason = "Animation sound preview is unavailable: " + error.Message; return false; }
        }
    }

    public void Stop()
    {
        lock (_gate) { if (!_disposed) _native?.Stop(); }
    }
    public void StopTrack(string track)
    {
        lock (_gate) { if (!_disposed) _native?.Stop(track); }
    }

    public bool TryGetDurationMs(string absolutePath, out double durationMs)
    {
        lock (_gate)
        {
            durationMs = 0;
            if (_disposed || Environment.CurrentManagedThreadId != _ownerThread ||
                !Path.IsPathFullyQualified(absolutePath)) return false;
            try
            {
                var file = new FileInfo(absolutePath);
                if (!file.Exists || file.Length <= 0 || file.Length > MaximumInputBytes) return false;
                if (!_attempted)
                {
                    _attempted = true;
                    _native = NativePlayer.TryCreate(installationPath, out _unavailable);
                }
                return _native is not null && _native.TryGetDurationMs(file.FullName, out durationMs);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or
                DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
            { return false; }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            if (_native is not null && Environment.CurrentManagedThreadId != _ownerThread)
                throw new InvalidOperationException("Dispose animation audio on the editor thread that created its device.");
            _disposed = true;
            _native?.Dispose(); _native = null;
        }
    }

    private sealed class NativePlayer : IDisposable
    {
        private const int MaximumClips = 32;
        private const long MaximumCacheBytes = 32 * 1024 * 1024;
        private const int MaximumTracks = 19; // The Wesnoth FX channel pool.
        private static readonly object InitializationGate = new();
        private readonly nint _sdlLibrary;
        private readonly nint _mixerLibrary;
        private readonly Dictionary<string, CachedAudio> _audio = new(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        private readonly List<nint> _tracks = [];
        private readonly Dictionary<nint, string> _trackNames = [];
        private readonly Init _init;
        private readonly Quit _quit;
        private readonly CreateMixer _createMixer;
        private readonly Destroy _destroyMixer;
        private readonly LoadAudio _loadAudio;
        private readonly Destroy _destroyAudio;
        private readonly CreateTrack _createTrack;
        private readonly Destroy _destroyTrack;
        private readonly SetTrackAudio _setTrackAudio;
        private readonly PlayTrack _playTrack;
        private readonly StopTrack _stopTrack;
        private readonly TrackPlaying _trackPlaying;
        private readonly GetAudioDuration _getAudioDuration;
        private readonly AudioFramesToMs _audioFramesToMs;
        private readonly GetError _getError;
        private nint _mixer;
        private bool _initialized;
        private bool _disposed;
        private long _sequence;

        private sealed record CachedAudio(nint Pointer, string Hash, long Length, long Sequence);

        private NativePlayer(nint sdlLibrary, nint mixerLibrary)
        {
            _sdlLibrary = sdlLibrary; _mixerLibrary = mixerLibrary;
            _init = Export<Init>(mixerLibrary, "MIX_Init");
            _quit = Export<Quit>(mixerLibrary, "MIX_Quit");
            _createMixer = Export<CreateMixer>(mixerLibrary, "MIX_CreateMixerDevice");
            _destroyMixer = Export<Destroy>(mixerLibrary, "MIX_DestroyMixer");
            _loadAudio = Export<LoadAudio>(mixerLibrary, "MIX_LoadAudio");
            _destroyAudio = Export<Destroy>(mixerLibrary, "MIX_DestroyAudio");
            _createTrack = Export<CreateTrack>(mixerLibrary, "MIX_CreateTrack");
            _destroyTrack = Export<Destroy>(mixerLibrary, "MIX_DestroyTrack");
            _setTrackAudio = Export<SetTrackAudio>(mixerLibrary, "MIX_SetTrackAudio");
            _playTrack = Export<PlayTrack>(mixerLibrary, "MIX_PlayTrack");
            _stopTrack = Export<StopTrack>(mixerLibrary, "MIX_StopTrack");
            _trackPlaying = Export<TrackPlaying>(mixerLibrary, "MIX_TrackPlaying");
            _getAudioDuration = Export<GetAudioDuration>(mixerLibrary, "MIX_GetAudioDuration");
            _audioFramesToMs = Export<AudioFramesToMs>(mixerLibrary, "MIX_AudioFramesToMS");
            _getError = Export<GetError>(sdlLibrary, "SDL_GetError");
        }

        internal static NativePlayer? TryCreate(string? installation, out string? reason)
        {
            reason = null;
            if (string.IsNullOrWhiteSpace(installation))
            { reason = "Choose a Wesnoth installation for sound preview."; return null; }
            nint sdl = 0, mixer = 0;
            NativePlayer? player = null;
            try
            {
                var root = Path.GetFullPath(installation);
                if (File.Exists(root)) root = Path.GetDirectoryName(root)!;
                var names = OperatingSystem.IsWindows() ? new[] { "SDL3.dll", "SDL3_mixer.dll" }
                    : OperatingSystem.IsMacOS() ? new[] { "libSDL3.dylib", "libSDL3_mixer.dylib" }
                    : new[] { "libSDL3.so.0", "libSDL3_mixer.so.0" };
                var directory = new[] { root, Path.Combine(root, "lib"), Path.Combine(root, "lib64") }
                    .FirstOrDefault(folder => names.All(name => File.Exists(Path.Combine(folder, name))));
                if (directory is null)
                { reason = "The selected installation has no supported SDL3_mixer preview libraries."; return null; }
                var search = DllImportSearchPath.UseDllDirectoryForDependencies | DllImportSearchPath.SafeDirectories;
                sdl = NativeLibrary.Load(Path.Combine(directory, names[0]), Assembly.GetExecutingAssembly(), search);
                mixer = NativeLibrary.Load(Path.Combine(directory, names[1]), Assembly.GetExecutingAssembly(), search);
                player = new(sdl, mixer);
                lock (InitializationGate)
                {
                    if (!player._init()) { reason = player.Error(); player.Dispose(); return null; }
                    player._initialized = true;
                }
                player._mixer = player._createMixer(uint.MaxValue, 0);
                if (player._mixer == 0) { reason = player.Error(); player.Dispose(); return null; }
                return player;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or
                DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
            {
                reason = "SDL3_mixer audio preview is unavailable: " + error.Message;
                if (player is not null) player.Dispose();
                else { if (mixer != 0) NativeLibrary.Free(mixer); if (sdl != 0) NativeLibrary.Free(sdl); }
                return null;
            }
        }

        internal bool TryPlay(string path, string name, out string? reason)
        {
            reason = null;
            foreach (var ended in _tracks.Where(track => !_trackPlaying(track)).ToArray())
            { _destroyTrack(ended); _tracks.Remove(ended); _trackNames.Remove(ended); }
            if (_tracks.Count >= MaximumTracks)
            { reason = $"All {MaximumTracks} animation sound channels are busy."; return false; }

            var cached = GetOrLoadAudio(path, out reason);
            if (cached is null) return false;
            var track = _createTrack(_mixer);
            if (track == 0) { reason = Error(); return false; }
            if (!_setTrackAudio(track, cached.Pointer) || !_playTrack(track, 0))
            { reason = Error(); _destroyTrack(track); return false; }
            _tracks.Add(track);
            _trackNames[track] = name;
            return true;
        }

        internal bool HasPlayingVoices => _tracks.Any(track => _trackPlaying(track));

        internal bool TryGetDurationMs(string path, out double durationMs)
        {
            durationMs = 0;
            var cached = GetOrLoadAudio(path, out _);
            if (cached is null) return false;
            var frames = _getAudioDuration(cached.Pointer);
            if (frames < 0) return false; // Unknown/infinite streams are not short sound clips.
            var milliseconds = _audioFramesToMs(cached.Pointer, frames);
            if (milliseconds <= 0 || milliseconds > int.MaxValue) return false;
            durationMs = milliseconds;
            return true;
        }

        private CachedAudio? GetOrLoadAudio(string path, out string? reason)
        {
            reason = null;

            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (file.Length <= 0 || file.Length > MaximumInputBytes)
            { reason = "Choose an available sound smaller than 16 MiB."; return null; }
            var hash = Convert.ToHexString(SHA256.HashData(file));
            if (_audio.TryGetValue(path, out var cached) && cached.Hash != hash)
            { _destroyAudio(cached.Pointer); _audio.Remove(path); cached = null; }
            if (cached is null)
            {
                var audio = _loadAudio(_mixer, path, false);
                if (audio == 0) { reason = Error(); return null; }
                while (_audio.Count >= MaximumClips || _audio.Values.Sum(item => item.Length) + file.Length > MaximumCacheBytes)
                {
                    var oldest = _audio.MinBy(pair => pair.Value.Sequence);
                    _destroyAudio(oldest.Value.Pointer); _audio.Remove(oldest.Key);
                }
                cached = new(audio, hash, file.Length, ++_sequence);
                _audio[path] = cached;
            }
            else _audio[path] = cached with { Sequence = ++_sequence };
            return cached;
        }

        internal void Stop(string? name = null)
        {
            foreach (var track in _tracks.Where(track => name is null || _trackNames[track] == name).ToArray())
            {
                _stopTrack(track, 0);
                _destroyTrack(track);
                _tracks.Remove(track);
                _trackNames.Remove(track);
            }
        }

        public void Dispose()
        {
            if (_disposed) return; _disposed = true;
            Stop();
            foreach (var clip in _audio.Values) _destroyAudio(clip.Pointer);
            _audio.Clear();
            if (_mixer != 0) { _destroyMixer(_mixer); _mixer = 0; }
            if (_initialized) { lock (InitializationGate) _quit(); _initialized = false; }
            NativeLibrary.Free(_mixerLibrary); NativeLibrary.Free(_sdlLibrary);
        }

        private string Error() => Marshal.PtrToStringUTF8(_getError()) is { Length: > 0 } message
            ? "Animation audio: " + message : "The selected audio backend could not preview this sound.";
        private static T Export<T>(nint library, string name) where T : Delegate
            => Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(library, name));

        // Signatures verified against official SDL3 / SDL3_mixer headers and API docs.
        // https://wiki.libsdl.org/SDL3_mixer/CategoryAPI
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] [return: MarshalAs(UnmanagedType.I1)] private delegate bool Init();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void Quit();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate nint CreateMixer(uint device, nint specification);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void Destroy(nint value);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate nint LoadAudio(nint mixer, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, [MarshalAs(UnmanagedType.I1)] bool predecode);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate nint CreateTrack(nint mixer);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] [return: MarshalAs(UnmanagedType.I1)] private delegate bool SetTrackAudio(nint track, nint audio);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] [return: MarshalAs(UnmanagedType.I1)] private delegate bool PlayTrack(nint track, uint options);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] [return: MarshalAs(UnmanagedType.I1)] private delegate bool StopTrack(nint track, long fadeFrames);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] [return: MarshalAs(UnmanagedType.I1)] private delegate bool TrackPlaying(nint track);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate long GetAudioDuration(nint audio);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate long AudioFramesToMs(nint audio, long frames);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate nint GetError();
    }
}
