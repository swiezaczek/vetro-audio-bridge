using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace VetroAudioBridge
{
    internal sealed class PcmHistoryRing
    {
        public const int DefaultCapacityBytes = 3 * 1024 * 1024; // 3 MB (~3.6 s 5.1 / ~2.7 s 7.1 S24LE; lazy-allocated, freed on Dispose)
        private const int MaxChunks = 512;

        private struct ChunkMeta
        {
            public int Offset;
            public int Length;
            public double PtsMs;
            public double EndPtsMs;
        }

        private readonly int _capacityBytes;
        private byte[]? _ring;
        private readonly ChunkMeta[] _chunks = new ChunkMeta[MaxChunks];
        private int _headChunk;
        private int _chunkCount;
        private int _usedBytes;
        private int _writePos;
        private int _replayOffset = -1;
        private byte[] _replayScratch = Array.Empty<byte>();
        private int _formatChannels;
        private bool _formatStereoDownmix;

        public PcmHistoryRing(int capacityBytes = DefaultCapacityBytes)
        {
            _capacityBytes = Math.Max(65536, capacityBytes);
        }

        public int Count => _chunkCount;
        public int UsedBytes => _usedBytes;
        public bool HasReplayPending => _replayOffset >= 0 && _replayOffset < _chunkCount;
        public double OldestPtsMs => _chunkCount > 0 ? _chunks[_headChunk].PtsMs : 0.0;
        public double NewestEndPtsMs => _chunkCount > 0 ? _chunks[(_headChunk + _chunkCount - 1) % MaxChunks].EndPtsMs : 0.0;

        public void Append(byte[] buf, int offset, int length, double ptsMs, double endPtsMs, int channels, bool stereoDownmix)
        {
            if (length <= 0 || length > _capacityBytes) return;
            if (_chunkCount > 0 && (_formatChannels != channels || _formatStereoDownmix != stereoDownmix))
            {
                Clear();
            }
            _ring ??= new byte[_capacityBytes];
            _formatChannels = channels;
            _formatStereoDownmix = stereoDownmix;

            while (_chunkCount >= MaxChunks || (_usedBytes + length) > _capacityBytes)
            {
                PopOldest();
            }

            int first = Math.Min(length, _capacityBytes - _writePos);
            Buffer.BlockCopy(buf, offset, _ring, _writePos, first);
            if (length > first)
            {
                Buffer.BlockCopy(buf, offset + first, _ring, 0, length - first);
            }

            int tail = (_headChunk + _chunkCount) % MaxChunks;
            _chunks[tail] = new ChunkMeta
            {
                Offset = _writePos,
                Length = length,
                PtsMs = ptsMs,
                EndPtsMs = endPtsMs
            };
            _writePos = (_writePos + length) % _capacityBytes;
            _usedBytes += length;
            _chunkCount++;
        }

        public bool Covers(double targetPtsMs, int channels, bool stereoDownmix)
        {
            return _chunkCount > 0 &&
                   _formatChannels == channels &&
                   _formatStereoDownmix == stereoDownmix &&
                   targetPtsMs >= OldestPtsMs - 250.0 &&
                   targetPtsMs <= NewestEndPtsMs + 100.0;
        }

        public bool TryStageReplay(double targetPtsMs, int channels, bool stereoDownmix)
        {
            if (!Covers(targetPtsMs, channels, stereoDownmix))
            {
                _replayOffset = -1;
                return false;
            }
            for (int i = 0; i < _chunkCount; i++)
            {
                var m = _chunks[(_headChunk + i) % MaxChunks];
                if (m.EndPtsMs > targetPtsMs - 15.0)
                {
                    _replayOffset = i;
                    return true;
                }
            }
            _replayOffset = -1;
            return false;
        }

        public bool TryDequeueReplay(out byte[] buf, out int length, out double ptsMs, out double endPtsMs)
        {
            if (!HasReplayPending || _ring == null)
            {
                buf = Array.Empty<byte>();
                length = 0;
                ptsMs = 0;
                endPtsMs = 0;
                return false;
            }
            var m = _chunks[(_headChunk + _replayOffset) % MaxChunks];
            _replayOffset++;
            if (_replayOffset >= _chunkCount)
            {
                _replayOffset = -1;
            }
            if (_replayScratch.Length < m.Length)
            {
                _replayScratch = new byte[Math.Max(m.Length, 16384)];
            }
            int first = Math.Min(m.Length, _capacityBytes - m.Offset);
            Buffer.BlockCopy(_ring, m.Offset, _replayScratch, 0, first);
            if (m.Length > first)
            {
                Buffer.BlockCopy(_ring, 0, _replayScratch, first, m.Length - first);
            }
            buf = _replayScratch;
            length = m.Length;
            ptsMs = m.PtsMs;
            endPtsMs = m.EndPtsMs;
            return true;
        }

        public void CancelReplay()
        {
            _replayOffset = -1;
        }

        public void Clear()
        {
            _headChunk = 0;
            _chunkCount = 0;
            _usedBytes = 0;
            _writePos = 0;
            _replayOffset = -1;
        }

        public void Release()
        {
            Clear();
            _ring = null;
            _replayScratch = Array.Empty<byte>();
        }

        private void PopOldest()
        {
            if (_chunkCount <= 0) return;
            _usedBytes -= _chunks[_headChunk].Length;
            if (_usedBytes < 0) _usedBytes = 0;
            _headChunk = (_headChunk + 1) % MaxChunks;
            _chunkCount--;
            if (_replayOffset > 0)
            {
                _replayOffset--;
            }
            else if (_chunkCount == 0)
            {
                _replayOffset = -1;
            }
        }
    }

    internal sealed class PlaybackSession : IDisposable
    {
        private readonly string _sessionId;
        private readonly AudioDecoder _decoder = new AudioDecoder();
        private readonly Resampler _resampler = new Resampler();
        private readonly PpiAudioOut _audioOut = new PpiAudioOut();
        private readonly PcmHistoryRing _pcmHistory = new PcmHistoryRing();
        private readonly object _stateLock = new object();
        private readonly object _ioLock = new object();
        private volatile bool _pendingReplayFromLiveClock;

        private Thread? _worker;
        private volatile bool _stopRequested;
        private volatile bool _playing;
        private volatile bool _buffering;
        private volatile bool _eof;
        private volatile bool _disposed;

        public const double CalibrationBaselineStereoDb = 6.0;
        public const double CalibrationBaseline51Db = 8.0;
        public const double CalibrationBaseline71Db = 10.0;

        private bool _stereoDownmix;
        private double _gainTrimDb;
        private double _clientGainDb;
        private double _dialogBoostDb;
        private NightModeLevel _nightMode = NightModeLevel.Off;
        private EarcDspMode _earcDspMode = EarcDspMode.BitExact;
        private TvDspGuardMode _tvDspGuard = TvDspGuardMode.Full;
        private double CurrentBaselineGainDb
        {
            get
            {
                var t = _decoder.ActiveTrack;
                if (_stereoDownmix || (t != null && t.Channels <= 2)) return CalibrationBaselineStereoDb;
                return DesiredOutChannels() > 6 ? CalibrationBaseline71Db : CalibrationBaseline51Db;
            }
        }
        public static NightModeLevel ParseNightMode(string? s) =>
            string.Equals(s, "strong", StringComparison.OrdinalIgnoreCase) ? NightModeLevel.Strong :
            (string.Equals(s, "light", StringComparison.OrdinalIgnoreCase) ? NightModeLevel.Light : NightModeLevel.Off);

        public static string FormatNightMode(NightModeLevel m) => m switch
        {
            NightModeLevel.Strong => "strong",
            NightModeLevel.Light => "light",
            _ => "off"
        };

        public static EarcDspMode ParseEarcDspMode(string? s) =>
            string.Equals(s, "keep-dsp", StringComparison.OrdinalIgnoreCase) ? EarcDspMode.KeepDsp :
            (string.Equals(s, "off", StringComparison.OrdinalIgnoreCase) ? EarcDspMode.Off : EarcDspMode.BitExact);

        public static string FormatEarcDspMode(EarcDspMode m) => m switch
        {
            EarcDspMode.KeepDsp => "keep-dsp",
            EarcDspMode.Off => "off",
            _ => "bit-exact"
        };

        internal static DspParams ResolveEffectiveDsp(double baselineGainDb, double gainTrimDb, double clientGainDb,
            double dialogBoostDb, NightModeLevel nightMode, EarcDspMode earcDspMode, bool earcActive)
        {
            double cg = Math.Clamp(clientGainDb, 0.0, 24.0);
            if (earcActive && earcDspMode == EarcDspMode.BitExact)
            {
                return new DspParams(cg, 0.0, NightModeLevel.Off);
            }
            if (earcActive && earcDspMode == EarcDspMode.KeepDsp)
            {
                return new DspParams(cg, dialogBoostDb, nightMode);
            }
            double totalGainDb = (gainTrimDb <= -10.0 && cg <= 0.05)
                ? 0.0
                : (gainTrimDb <= -10.0 ? cg : Math.Clamp(baselineGainDb + gainTrimDb + cg, 0.0, 24.0));
            return new DspParams(totalGainDb, dialogBoostDb, nightMode);
        }

        private DspParams CurrentEffectiveDsp => ResolveEffectiveDsp(
            CurrentBaselineGainDb, _gainTrimDb, _clientGainDb, _dialogBoostDb, _nightMode, _earcDspMode, AlsaControl.IsExternalAudioActive);
        private double EffectiveGainDb => CurrentEffectiveDsp.GainDb;
        private int _avOffsetMs;
        private double _discardBeforeMs;
        private volatile bool _catchUpToLiveVideo;
        private long _catchUpStartTickMs;
        private bool _catchUpLeapfrogUsed;
        private double _videoClockAnchorMs;
        private long _videoClockAnchorTickMs;
        private double _baseWrittenPtsMs;
        private double _lastWrittenEndPtsMs;
        private bool _hasWrittenPts;
        private long _lastSyncTickMs;
        private double _lastVideoTimeMs;
        private double _lastDriftMs;
        private int _lastCompensation;
        private string? _lastError;
        private long _resyncCount;
        private int _highDriftStreak;
        private volatile bool _holdingForVideo;
        private volatile bool _needResamplerReset;
        private double _holdTargetAudioPtsMs;
        private long _holdStartedTickMs;
        private long _holdCount;
        private double _prevVideoTimeMs;
        private bool _videoAdvancing = true;
        private bool _hasPendingComp;
        private int _pendingCompDelta;
        private int _pendingCompDist;
        private bool _needAlsaReassert = true;
        private long _pacedBaseFrames;
        private ulong _lastUnderruns;
        private long _settleStartTickMs;
        private int _activeControlOps;
        private volatile bool _preSeekActive;
        private volatile bool _preSeekPendingDemuxSeek;
        private bool _hasPreSeekTarget;
        private long _preSeekTargetMs;
        private long _preSeekGen;
        private long _lastSeekTargetMs;
        private bool _openedPausedPrewarm;
        private readonly Stopwatch _playWall = new Stopwatch();
        private const double MaxWriteAheadMs = 620.0;
        private const double DspPipelineFloorMs = 240.0;

        // Diagnostics & flight recorder fields (leaf _diagLock only)
        private readonly object _diagLock = new object();
        private readonly string _openedAtUtc = DateTime.UtcNow.ToString("O");
        private long _playStartTickMs;
        private double _firstFrameLatencyMs = -1.0;
        private long _leapfrogCount;
        private long _jumpedTooFarCount;
        private long _fastForwardCatchUpCount;
        private long _pcmHistoryReplayHits;
        private long _syncCount;
        private double _driftMinMs = double.MaxValue;
        private double _driftMaxMs = double.MinValue;
        private double _driftSumMs;
        private double _maxAbsDriftMs;
        private long _underrunIncreaseEvents;
        private ulong _lastObservedUnderruns;
        private readonly int[] _chPeakAbs = new int[8];
        private long _peakSampledChunks;
        private long _nonZeroChunks;
        private readonly List<object> _syncSamples = new List<object>(250);
        private readonly List<object> _liveSnapshots = new List<object>(6);
        private object? _t3AfterRestore;
        private CancellationTokenSource? _liveProbeCts;
        private volatile bool _liveProbeScheduled;
        private object? _lastDebugSummary;

        public const long ActiveDec1DeadmanMs = 3000;

        public string SessionId => _sessionId;
        public object? LastDebugSummary => _lastDebugSummary;
        public long LastActivityTickMs => Volatile.Read(ref _lastSyncTickMs);
        public bool HasActiveControlOp => Volatile.Read(ref _activeControlOps) > 0;
        public bool IsActivelyFeedingDec1 => _playing && !_holdingForVideo && _audioOut.IsOpen;
        public bool WasDeadmanTripped => _deadmanTripped;
        public void CancelNetwork() => _decoder.CancelNetwork();

        private volatile bool _deadmanTripped;

        private bool IsSyncDeadmanExpired() =>
            _audioOut.IsOpen &&
            _playing &&
            !_holdingForVideo &&
            !HasActiveControlOp &&
            (Environment.TickCount64 - Volatile.Read(ref _lastSyncTickMs)) > ActiveDec1DeadmanMs;

        private bool TripDeadmanIfExpiredLocked()
        {
            if (!IsSyncDeadmanExpired()) return false;
            long syncAgeMs = Math.Max(0L, Environment.TickCount64 - Volatile.Read(ref _lastSyncTickMs));
            _deadmanTripped = true;
            _audioOut.CloseAndFlush();
            lock (_stateLock)
            {
                _playing = false;
                _needAlsaReassert = true;
                _playWall.Reset();
                Monitor.PulseAll(_stateLock);
            }
            DebugLog.RecordEvent("watchdog", "feeder_deadman_close_dec1", new { syncAgeMs }, _sessionId);
            return true;
        }

        private void CancelPreSeek()
        {
            _preSeekActive = false;
            Interlocked.Increment(ref _preSeekGen);
        }

        public PlaybackSession(string sessionId)
        {
            _sessionId = sessionId;
            _lastSyncTickMs = Environment.TickCount64;
        }

        public object Open(string url, Dictionary<string, string>? headers, int? streamIndex, int? audioOrdinal,
            long startPositionMs, bool paused, double gainDb, string? outputMode, int avOffsetMs, double gainTrimDb = 0.0,
            double dialogBoostDb = 0.0, string? nightMode = null, string? earcDspMode = null, string? tvDspGuard = null)
        {
            _decoder.Open(url, headers);
            var track = _decoder.SelectTrack(streamIndex, audioOrdinal);

            _stereoDownmix = string.Equals(outputMode, "stereo-downmix", StringComparison.OrdinalIgnoreCase);
            _clientGainDb = Math.Clamp(gainDb, 0.0, 24.0);
            _gainTrimDb = Math.Clamp(gainTrimDb, -10.0, 10.0);
            _dialogBoostDb = Math.Clamp(dialogBoostDb, 0.0, 9.0);
            _nightMode = ParseNightMode(nightMode);
            _earcDspMode = ParseEarcDspMode(earcDspMode);
            _tvDspGuard = AlsaControl.ParseTvDspGuardMode(tvDspGuard);
            _avOffsetMs = Math.Clamp(avOffsetMs, -1000, 1000);
            _baseWrittenPtsMs = Math.Max(0, startPositionMs);
            _lastWrittenEndPtsMs = _baseWrittenPtsMs;
            _hasWrittenPts = false;
            _lastVideoTimeMs = Math.Max(0, startPositionMs);
            _videoClockAnchorMs = Math.Max(0, startPositionMs);
            _videoClockAnchorTickMs = Environment.TickCount64;
            _prevVideoTimeMs = _videoClockAnchorMs;
            _videoAdvancing = true;
            _holdingForVideo = false;
            _needResamplerReset = false;
            _catchUpToLiveVideo = !paused;
            _catchUpStartTickMs = Environment.TickCount64;
            _catchUpLeapfrogUsed = false;
            _lastSyncTickMs = Environment.TickCount64;
            _hasPendingComp = false;
            _lastCompensation = 0;
            _highDriftStreak = 0;
            _needAlsaReassert = true;
            _pacedBaseFrames = 0;
            _lastUnderruns = 0;

            _lastSeekTargetMs = Math.Max(0, startPositionMs);
            _hasPreSeekTarget = false;
            _preSeekActive = false;
            _openedPausedPrewarm = false;

            if (startPositionMs > 0)
            {
                _decoder.Seek(startPositionMs);
                _discardBeforeMs = startPositionMs;
            }
            if (paused)
            {
                // Pre-warm 4 MB gently in the background while AVPlay prepares, then pause read-ahead until Play().
                _decoder.SetReadAheadPaused(true, 4 * 1024 * 1024, gentlePacing: true);
                _decoder.PrewarmStreaming();
                _openedPausedPrewarm = true;
                _ = AlsaControl.WarmupForSessionAsync(_tvDspGuard, CurrentEffectiveDsp.IsBitExact);
            }
            else
            {
                _decoder.SetReadAheadPaused(false);
                _decoder.PrewarmStreaming();
            }

            int outCh = (!_stereoDownmix && track.Channels > 6) ? 8 : 6;
            _playing = !paused;
            _playStartTickMs = paused ? 0 : Environment.TickCount64;
            if (!paused)
            {
                _playWall.Reset();
            }

            DebugLog.RecordEvent("session", "open", new
            {
                urlFingerprint = DebugLog.RedactUrlFingerprint(url),
                startPositionMs,
                paused,
                outputMode = _stereoDownmix ? "stereo-downmix" : "auto-mch",
                outCh,
                track = FormatTrack(track),
                earcActive = AlsaControl.IsEarcActive,
                earcDspMode = FormatEarcDspMode(_earcDspMode),
                tvDspGuard = AlsaControl.FormatTvDspGuardMode(_tvDspGuard),
                gainTrimDb = _gainTrimDb,
                dialogBoostDb = _dialogBoostDb,
                nightMode = FormatNightMode(_nightMode)
            }, _sessionId);
            DebugLog.PersistLastSessionSummary(BuildDebugSummary("open"));

            _worker = new Thread(DecodeAndFeedLoop) { IsBackground = true, Name = "vab-feeder", Priority = ThreadPriority.AboveNormal };
            _worker.Start();

            return new
            {
                ok = true,
                sessionId = _sessionId,
                track = FormatTrack(track),
                outputFormat = new { sampleRate = PpiAudioOut.SampleRate, bitDepth = PpiAudioOut.BitDepth, channels = outCh, mode = _stereoDownmix ? "stereo-downmix" : "auto-mch" },
                initialBufferedMs = 0
            };
        }

        public object Play(long? positionMs)
        {
            Volatile.Write(ref _lastSyncTickMs, Environment.TickCount64);
            Interlocked.Increment(ref _activeControlOps);
            try
            {
                CancelPreSeek();
                lock (_ioLock)
                {
                    lock (_stateLock)
                    {
                        if (_disposed) throw new ObjectDisposedException(nameof(PlaybackSession));
                        bool wasPlaying = _playing;
                        bool wasOpenedPausedPrewarm = _openedPausedPrewarm;
                        _openedPausedPrewarm = false;
                        _preSeekPendingDemuxSeek = false;
                        _hasPreSeekTarget = false;
                        Volatile.Write(ref _lastSyncTickMs, Environment.TickCount64);
                    if (positionMs.HasValue)
                    {
                        long pos = Math.Max(0, positionMs.Value);
                        _lastVideoTimeMs = pos;
                        UpdateVideoClockAnchorLocked(pos, resetAdvancing: true);
                        int outCh = DesiredOutChannels();
                        bool canReplayFromHistory = !_audioOut.IsOpen && _pcmHistory.Covers(pos, outCh, _stereoDownmix);
                        if (canReplayFromHistory)
                        {
                            // Resume after Pause(), PreSeek, or transient AVPlay buffering blip directly from RAM PCM history:
                            // zero HTTP seek, zero 20 MB ring teardown, zero 560 ms silence gap.
                            _pendingReplayFromLiveClock = true;
                            _discardBeforeMs = pos;
                            _catchUpToLiveVideo = true;
                            _catchUpStartTickMs = Environment.TickCount64;
                            _catchUpLeapfrogUsed = false;
                            _baseWrittenPtsMs = pos;
                            _lastWrittenEndPtsMs = pos;
                            _hasWrittenPts = false;
                            _pacedBaseFrames = 0;
                            _lastUnderruns = 0;
                            _playWall.Reset();
                        }
                        else
                        {
                            _pendingReplayFromLiveClock = false;
                            _pcmHistory.CancelReplay();
                            double currentEst = _audioOut.IsOpen && _hasWrittenPts
                                ? CurrentEstimatedAudioMsLocked()
                                : (_decoder.HasCurrentPts ? _decoder.CurrentPtsMs : _baseWrittenPtsMs);
                            double delta = pos - currentEst;
                            // If Open(startPositionMs, paused:true) already performed a backward Cue seek
                            // and has not decoded yet, AVPlay landing slightly before startPositionMs (within 8 s)
                            // is almost certainly on the SAME backward keyframe -> reuse the pre-warmed ring!
                            bool reusePrewarmedBackwardCue =
                                wasOpenedPausedPrewarm &&
                                !_hasWrittenPts &&
                                !_decoder.HasDecodedSinceSeek &&
                                delta < -300 &&
                                delta >= -8000;
                            if (reusePrewarmedBackwardCue)
                            {
                                _discardBeforeMs = pos;
                                _catchUpToLiveVideo = true;
                                _catchUpStartTickMs = Environment.TickCount64;
                                _catchUpLeapfrogUsed = false;
                                _baseWrittenPtsMs = pos;
                                _lastWrittenEndPtsMs = pos;
                                _pacedBaseFrames = 0;
                                _lastUnderruns = 0;
                                _playWall.Reset();
                            }
                            else if (delta < -300 || delta > 8000)
                            {
                                _audioOut.CloseAndFlush();
                                _pcmHistory.Clear();
                                _resampler.Reset();
                                _hasPendingComp = false;
                                _lastCompensation = 0;
                                _decoder.Seek(pos);
                                _lastSeekTargetMs = pos;
                                _discardBeforeMs = pos;
                                _catchUpToLiveVideo = true;
                                _catchUpStartTickMs = Environment.TickCount64;
                                _catchUpLeapfrogUsed = false;
                                _baseWrittenPtsMs = pos;
                                _lastWrittenEndPtsMs = pos;
                                _hasWrittenPts = false;
                                _pacedBaseFrames = 0;
                                _lastUnderruns = 0;
                                _playWall.Reset();
                            }
                            else if (delta > 300)
                            {
                                // Slightly ahead (e.g. startup latency or duplicate play): catch up forward
                                // in the already-open stream without seeking or tearing down TCP.
                                if (_hasWrittenPts)
                                {
                                    _audioOut.CloseAndFlush();
                                }
                                _pcmHistory.Clear();
                                _resampler.Reset();
                                _hasPendingComp = false;
                                _lastCompensation = 0;
                                _discardBeforeMs = pos;
                                _catchUpToLiveVideo = true;
                                _catchUpStartTickMs = Environment.TickCount64;
                                _catchUpLeapfrogUsed = false;
                                _baseWrittenPtsMs = pos;
                                _lastWrittenEndPtsMs = pos;
                                _hasWrittenPts = false;
                                _pacedBaseFrames = 0;
                                _lastUnderruns = 0;
                                _playWall.Reset();
                            }
                            else if (!_hasWrittenPts)
                            {
                                _discardBeforeMs = pos;
                                _catchUpToLiveVideo = true;
                                _catchUpStartTickMs = Environment.TickCount64;
                                _catchUpLeapfrogUsed = false;
                                _baseWrittenPtsMs = pos;
                                _lastWrittenEndPtsMs = pos;
                            }
                        }
                    }
                    else if (!_audioOut.IsOpen && _pcmHistory.Covers(_lastVideoTimeMs, DesiredOutChannels(), _stereoDownmix))
                    {
                        UpdateVideoClockAnchorLocked(_lastVideoTimeMs, resetAdvancing: true);
                        _pendingReplayFromLiveClock = true;
                        _discardBeforeMs = _lastVideoTimeMs;
                        _catchUpToLiveVideo = true;
                        _catchUpStartTickMs = Environment.TickCount64;
                        _catchUpLeapfrogUsed = false;
                        _baseWrittenPtsMs = _lastVideoTimeMs;
                        _lastWrittenEndPtsMs = _lastVideoTimeMs;
                        _hasWrittenPts = false;
                        _pacedBaseFrames = 0;
                        _lastUnderruns = 0;
                        _playWall.Reset();
                    }
                    // Assert DEC1 routing & unmute when resuming an already-open DEC1 handle; otherwise
                    // DecodeAndFeedLoop opens DEC1 lazily on the first decoded PCM frame right before FirstFeed.
                    if (_audioOut.IsOpen)
                    {
                        if (_needAlsaReassert || !AlsaControl.IsRouteActive || AlsaControl.HasOutputRouteChangedFast())
                        {
                            AlsaControl.ActivateDec1(!_stereoDownmix, _tvDspGuard, CurrentEffectiveDsp.IsBitExact);
                            _needAlsaReassert = false;
                        }
                        if (!_playWall.IsRunning)
                        {
                            _pacedBaseFrames = _audioOut.WrittenFrames;
                            _playWall.Restart();
                        }
                    }
                    _buffering = false;
                    _eof = false;
                    _deadmanTripped = false;
                    _highDriftStreak = 0;
                    _holdingForVideo = false;
                    _needResamplerReset = false;
                    _videoAdvancing = true;
                    _decoder.SetReadAheadPaused(false);
                    _decoder.PrewarmStreaming();
                    _playing = true;
                    if (!wasPlaying || _playStartTickMs == 0) _playStartTickMs = Environment.TickCount64;
                    Monitor.PulseAll(_stateLock);
                }
            }
            }
            finally
            {
                Volatile.Write(ref _lastSyncTickMs, Environment.TickCount64);
                Interlocked.Decrement(ref _activeControlOps);
            }
            DebugLog.RecordEvent("session", "play", new { positionMs, pcmReplay = _pendingReplayFromLiveClock }, _sessionId);
            return BuildStatus();
        }

        public object Pause(long? positionMs)
        {
            Volatile.Write(ref _lastSyncTickMs, Environment.TickCount64);
            Interlocked.Increment(ref _activeControlOps);
            try
            {
            CancelPreSeek();
            _playing = false;
            _holdingForVideo = false;
            _decoder.SetReadAheadPaused(true);
            lock (_ioLock)
            {
                lock (_stateLock)
                {
                    Volatile.Write(ref _lastSyncTickMs, Environment.TickCount64);
                    _preSeekPendingDemuxSeek = false;
                    _hasPreSeekTarget = false;
                    _needAlsaReassert = true;
                    _pendingReplayFromLiveClock = false;
                    _pcmHistory.CancelReplay();
                    _pacedBaseFrames = 0;
                    _lastUnderruns = 0;
                    _playWall.Reset();
                    _audioOut.CloseAndFlush();
                    _resampler.Reset();
                    _needResamplerReset = false;
                    _hasPendingComp = false;
                    _lastCompensation = 0;
                    _highDriftStreak = 0;
                    _catchUpToLiveVideo = false;
                    if (positionMs.HasValue)
                    {
                        long pos = Math.Max(0, positionMs.Value);
                        _lastVideoTimeMs = pos;
                        UpdateVideoClockAnchorLocked(pos, resetAdvancing: true);
                        _baseWrittenPtsMs = pos;
                        _lastWrittenEndPtsMs = _baseWrittenPtsMs;
                        _hasWrittenPts = false;
                    }
                    Monitor.PulseAll(_stateLock);
                }
            }
            }
            finally
            {
                Volatile.Write(ref _lastSyncTickMs, Environment.TickCount64);
                Interlocked.Decrement(ref _activeControlOps);
            }
            CancelLiveProbe();
            DebugLog.RecordEvent("session", "pause", new { positionMs }, _sessionId);
            return BuildStatus();
        }

        public object SeekStart(long? targetMs)
        {
            Volatile.Write(ref _lastSyncTickMs, Environment.TickCount64);
            Interlocked.Increment(ref _activeControlOps);
            try
            {
                CancelPreSeek();
                _playing = false;
                _holdingForVideo = false;
                lock (_ioLock)
                {
                    lock (_stateLock)
                    {
                        if (_disposed) throw new ObjectDisposedException(nameof(PlaybackSession));
                        Volatile.Write(ref _lastSyncTickMs, Environment.TickCount64);
                        _openedPausedPrewarm = false;
                        _pendingReplayFromLiveClock = false;
                        _pcmHistory.CancelReplay();
                        _pacedBaseFrames = 0;
                        _lastUnderruns = 0;
                        _playWall.Reset();
                        _audioOut.CloseAndFlush();
                        if (!AlsaControl.IsRouteActive)
                        {
                            _needAlsaReassert = true;
                        }
                        _needResamplerReset = false;
                        _hasPendingComp = false;
                        _lastCompensation = 0;
                        _highDriftStreak = 0;
                        _catchUpToLiveVideo = false;

                        if (targetMs.HasValue)
                        {
                            long target = Math.Max(0, targetMs.Value);
                            _lastVideoTimeMs = target;
                            UpdateVideoClockAnchorLocked(target, resetAdvancing: true);
                            _pcmHistory.Clear();
                            _baseWrittenPtsMs = target;
                            _lastWrittenEndPtsMs = target;
                            _hasWrittenPts = false;
                            _discardBeforeMs = Math.Max(0, target - 1000);
                            _eof = false;
                            _preSeekTargetMs = target;
                            _hasPreSeekTarget = true;
                            _preSeekPendingDemuxSeek = true;
                            _preSeekActive = true;
                        }
                        else
                        {
                            _hasPreSeekTarget = false;
                            _preSeekPendingDemuxSeek = false;
                            _decoder.SetReadAheadPaused(true, 0, gentlePacing: true);
                        }
                        Monitor.PulseAll(_stateLock);
                    }
                }
            }
            finally
            {
                Volatile.Write(ref _lastSyncTickMs, Environment.TickCount64);
                Interlocked.Decrement(ref _activeControlOps);
            }
            CancelLiveProbe();
            DebugLog.RecordEvent("session", "seek_start", new { targetMs }, _sessionId);
            return BuildStatus();
        }

        public object Seek(long positionMs, bool? paused)
        {
            Volatile.Write(ref _lastSyncTickMs, Environment.TickCount64);
            Interlocked.Increment(ref _activeControlOps);
            string seekPath = "seek_miss";
            try
            {
            CancelPreSeek();
            long target = Math.Max(0, positionMs);
            _playing = false;
            _holdingForVideo = false;
            lock (_ioLock)
            {
                lock (_stateLock)
                {
                    if (_disposed) throw new ObjectDisposedException(nameof(PlaybackSession));
                    Volatile.Write(ref _lastSyncTickMs, Environment.TickCount64);
                    _openedPausedPrewarm = false;
                    _pacedBaseFrames = 0;
                    _lastUnderruns = 0;
                    _playWall.Reset();
                    _audioOut.CloseAndFlush();
                    if (!AlsaControl.IsRouteActive)
                    {
                        _needAlsaReassert = true;
                    }
                    _needResamplerReset = false;
                    _hasPendingComp = false;
                    _lastCompensation = 0;
                    _highDriftStreak = 0;
                    _lastVideoTimeMs = target;
                    UpdateVideoClockAnchorLocked(target, resetAdvancing: true);
                    bool wantPlay = paused.HasValue ? !paused.Value : true;
                    int outCh = DesiredOutChannels();

                    bool preSeekDemuxPending = _preSeekPendingDemuxSeek;
                    _preSeekPendingDemuxSeek = false;
                    bool ramHit = _pcmHistory.Covers(target, outCh, _stereoDownmix);
                    bool hotForwardHit = !ramHit && !preSeekDemuxPending && (
                        (!_decoder.HasDecodedSinceSeek && _hasPreSeekTarget && _preSeekTargetMs <= target + 150 && (target - _preSeekTargetMs) <= 6000) ||
                        (_decoder.HasCurrentPts && _decoder.CurrentPtsMs <= target + 100 && (target - _decoder.CurrentPtsMs) <= 6000)
                    );
                    _hasPreSeekTarget = false;

                    if (ramHit)
                    {
                        // Case A: RAM Hit in _pcmHistory - keep _pcmHistory and _resampler intact for zero-gap replay
                        seekPath = "ram_hit";
                        _pcmHistory.CancelReplay();
                        _pendingReplayFromLiveClock = wantPlay;
                        if (wantPlay)
                        {
                            _decoder.SetReadAheadPaused(false);
                            _decoder.PrewarmStreaming();
                        }
                        else
                        {
                            _decoder.SetReadAheadPaused(true, 4 * 1024 * 1024, gentlePacing: true);
                        }
                    }
                    else if (hotForwardHit)
                    {
                        // Case B: Hot Forward Ring Hit - stream is cleanly positioned just behind target
                        seekPath = "hot_forward";
                        _pendingReplayFromLiveClock = false;
                        _pcmHistory.Clear();
                        _resampler.Reset();
                        if (wantPlay)
                        {
                            _decoder.SetReadAheadPaused(false);
                            _decoder.PrewarmStreaming();
                        }
                        else
                        {
                            _decoder.SetReadAheadPaused(true, 4 * 1024 * 1024, gentlePacing: true);
                        }
                    }
                    else
                    {
                        // Case C: Miss / legacy client - perform demuxer seek
                        seekPath = "seek_miss";
                        _pendingReplayFromLiveClock = false;
                        _pcmHistory.Clear();
                        _resampler.Reset();
                        _decoder.Seek(target, allowForwardCue: false);
                        _lastSeekTargetMs = target;
                        if (wantPlay)
                        {
                            _decoder.SetReadAheadPaused(false);
                            _decoder.PrewarmStreaming();
                        }
                        else
                        {
                            _decoder.SetReadAheadPaused(true, 4 * 1024 * 1024, gentlePacing: true);
                            _decoder.PrewarmStreaming();
                        }
                    }

                    _discardBeforeMs = target;
                    _catchUpToLiveVideo = wantPlay;
                    _catchUpStartTickMs = Environment.TickCount64;
                    _catchUpLeapfrogUsed = false;
                    _baseWrittenPtsMs = target;
                    _lastWrittenEndPtsMs = target;
                    _hasWrittenPts = false;
                    _eof = false;

                    if (wantPlay)
                    {
                        _playing = true;
                        _playStartTickMs = Environment.TickCount64;
                    }
                    Monitor.PulseAll(_stateLock);
                }
            }
            }
            finally
            {
                Volatile.Write(ref _lastSyncTickMs, Environment.TickCount64);
                Interlocked.Decrement(ref _activeControlOps);
            }
            CancelLiveProbe();
            DebugLog.RecordEvent("session", "seek", new { positionMs, paused, path = seekPath }, _sessionId);
            return BuildStatus();
        }

        private void FastForwardCatchUp(double adjustedVideoMs)
        {
            CancelPreSeek();
            _playing = false;
            _holdingForVideo = false;
            lock (_ioLock)
            {
                lock (_stateLock)
                {
                    if (_disposed) return;
                    _lastSyncTickMs = Environment.TickCount64;
                    _preSeekPendingDemuxSeek = false;
                    _hasPreSeekTarget = false;
                    _pendingReplayFromLiveClock = false;
                    _pcmHistory.Clear();
                    _pacedBaseFrames = 0;
                    _lastUnderruns = 0;
                    _playWall.Reset();
                    _audioOut.CloseAndFlush();
                    _resampler.Reset();
                    _needResamplerReset = false;
                    _hasPendingComp = false;
                    _lastCompensation = 0;
                    _highDriftStreak = 0;
                    UpdateVideoClockAnchorLocked(adjustedVideoMs, resetAdvancing: true);
                    _discardBeforeMs = Math.Max(0, adjustedVideoMs + _avOffsetMs);
                    _catchUpToLiveVideo = true;
                    _catchUpStartTickMs = Environment.TickCount64;
                    _catchUpLeapfrogUsed = false;
                    _baseWrittenPtsMs = Math.Max(0, adjustedVideoMs);
                    _lastWrittenEndPtsMs = _baseWrittenPtsMs;
                    _hasWrittenPts = false;
                    _eof = false;
                    _decoder.SetReadAheadPaused(false);
                    _decoder.PrewarmStreaming();
                    _playing = true;
                    Monitor.PulseAll(_stateLock);
                }
            }
            _fastForwardCatchUpCount++;
            DebugLog.RecordEvent("session", "fast_forward_catchup", new { adjustedVideoMs }, _sessionId);
        }

        public object SwitchTrack(int? streamIndex, int? audioOrdinal, long positionMs, bool? paused)
        {
            Volatile.Write(ref _lastSyncTickMs, Environment.TickCount64);
            Interlocked.Increment(ref _activeControlOps);
            try
            {
            CancelPreSeek();
            long target = Math.Max(0, positionMs);
            _playing = false;
            _holdingForVideo = false;
            TrackInfo newTrack;
            lock (_ioLock)
            {
                lock (_stateLock)
                {
                    if (_disposed) throw new ObjectDisposedException(nameof(PlaybackSession));
                    Volatile.Write(ref _lastSyncTickMs, Environment.TickCount64);
                    _openedPausedPrewarm = false;
                    _preSeekPendingDemuxSeek = false;
                    _hasPreSeekTarget = false;
                    _pendingReplayFromLiveClock = false;
                    _pcmHistory.Clear();
                    _pacedBaseFrames = 0;
                    _lastUnderruns = 0;
                    _playWall.Reset();
                    _audioOut.CloseAndFlush();
                    _resampler.Reset();
                    _needResamplerReset = false;
                    _hasPendingComp = false;
                    _lastCompensation = 0;
                    _highDriftStreak = 0;
                    _lastVideoTimeMs = target;
                    UpdateVideoClockAnchorLocked(target, resetAdvancing: true);
                    bool wantPlay = paused.HasValue ? !paused.Value : true;
                    newTrack = _decoder.SelectTrack(streamIndex, audioOrdinal);
                    if (target > 0)
                    {
                        _decoder.Seek(target);
                    }
                    _lastSeekTargetMs = target;
                    _decoder.SetReadAheadPaused(!wantPlay);
                    if (wantPlay)
                    {
                        _decoder.PrewarmStreaming();
                    }
                    _discardBeforeMs = target;
                    _catchUpToLiveVideo = wantPlay;
                    _catchUpStartTickMs = Environment.TickCount64;
                    _catchUpLeapfrogUsed = false;
                    _baseWrittenPtsMs = target;
                    _lastWrittenEndPtsMs = target;
                    _hasWrittenPts = false;
                    _eof = false;

                    if (wantPlay)
                    {
                        _playing = true;
                        _playStartTickMs = Environment.TickCount64;
                    }
                    Monitor.PulseAll(_stateLock);
                }
            }
            return new
            {
                ok = true,
                sessionId = _sessionId,
                track = FormatTrack(newTrack),
                outputFormat = new { sampleRate = PpiAudioOut.SampleRate, bitDepth = PpiAudioOut.BitDepth, channels = DesiredOutChannels(), mode = _stereoDownmix ? "stereo-downmix" : "auto-mch" }
            };
            }
            finally
            {
                Volatile.Write(ref _lastSyncTickMs, Environment.TickCount64);
                Interlocked.Decrement(ref _activeControlOps);
                CancelLiveProbe();
                DebugLog.RecordEvent("session", "switch_track", new { streamIndex, audioOrdinal, positionMs, paused }, _sessionId);
            }
        }

        public object UpdateConfig(string? outputMode, int? avOffsetMs, double? gainTrimDb = null,
            double? dialogBoostDb = null, string? nightMode = null, string? earcDspMode = null, string? tvDspGuard = null)
        {
            Volatile.Write(ref _lastSyncTickMs, Environment.TickCount64);
            Interlocked.Increment(ref _activeControlOps);
            try
            {
                CancelPreSeek();
                bool shouldUpdateTvDsp = false;
                TvDspGuardMode nextTvDspGuard = _tvDspGuard;
                bool nextIsBitExact = false;
                lock (_ioLock)
                {
                    lock (_stateLock)
                    {
                        if (_disposed) throw new ObjectDisposedException(nameof(PlaybackSession));
                        Volatile.Write(ref _lastSyncTickMs, Environment.TickCount64);
                        _preSeekPendingDemuxSeek = false;
                        _hasPreSeekTarget = false;
                        if (!string.IsNullOrEmpty(outputMode))
                        {
                            bool nextDownmix = string.Equals(outputMode, "stereo-downmix", StringComparison.OrdinalIgnoreCase);
                            if (nextDownmix != _stereoDownmix)
                            {
                                _stereoDownmix = nextDownmix;
                                int nextOutCh = DesiredOutChannels();
                                _pendingReplayFromLiveClock = false;
                                _pcmHistory.Clear();
                                _resampler.Reset();
                                _needResamplerReset = false;
                                _hasPendingComp = false;
                                _lastCompensation = 0;
                                if (NeedsAudioOutReopenForOutputModeChange(_audioOut.IsOpen, _audioOut.Channels, nextOutCh, AlsaControl.IsEarcActive))
                                {
                                    _audioOut.CloseAndFlush();
                                    _hasWrittenPts = false;
                                    _pacedBaseFrames = 0;
                                    _lastUnderruns = 0;
                                    _highDriftStreak = 0;
                                    _playWall.Reset();
                                }
                                if (AlsaControl.IsRouteActive)
                                {
                                    AlsaControl.UpdateOutputMode(!_stereoDownmix);
                                }
                            }
                        }
                        if (avOffsetMs.HasValue)
                        {
                            _avOffsetMs = Math.Clamp(avOffsetMs.Value, -1000, 1000);
                        }
                        if (gainTrimDb.HasValue)
                        {
                            _gainTrimDb = Math.Clamp(gainTrimDb.Value, -10.0, 10.0);
                            _pcmHistory.Clear();
                            shouldUpdateTvDsp = true;
                        }
                        if (dialogBoostDb.HasValue)
                        {
                            _dialogBoostDb = Math.Clamp(dialogBoostDb.Value, 0.0, 9.0);
                            _pcmHistory.Clear();
                            shouldUpdateTvDsp = true;
                        }
                        if (!string.IsNullOrEmpty(nightMode))
                        {
                            _nightMode = ParseNightMode(nightMode);
                            _pcmHistory.Clear();
                            shouldUpdateTvDsp = true;
                        }
                        if (!string.IsNullOrEmpty(earcDspMode))
                        {
                            _earcDspMode = ParseEarcDspMode(earcDspMode);
                            _pcmHistory.Clear();
                            shouldUpdateTvDsp = true;
                        }
                        if (!string.IsNullOrEmpty(tvDspGuard))
                        {
                            _tvDspGuard = AlsaControl.ParseTvDspGuardMode(tvDspGuard);
                            shouldUpdateTvDsp = true;
                        }
                        nextTvDspGuard = _tvDspGuard;
                        nextIsBitExact = CurrentEffectiveDsp.IsBitExact;
                    }
                }
                // Run AVOC TV DSP Guard outside _ioLock and _stateLock so 200 ms settle never stalls vab-feeder
                if (shouldUpdateTvDsp && !_disposed && (AlsaControl.IsRouteActive || AlsaControl.IsTvDspGuardEngaged || AlsaControl.IsTvDspDirty))
                {
                    AlsaControl.UpdateTvDspGuard(nextTvDspGuard, nextIsBitExact);
                }
            }
            finally
            {
                Volatile.Write(ref _lastSyncTickMs, Environment.TickCount64);
                Interlocked.Decrement(ref _activeControlOps);
            }
            DebugLog.RecordEvent("session", "config", new
            {
                outputMode = _stereoDownmix ? "stereo-downmix" : "auto-mch",
                avOffsetMs = _avOffsetMs,
                gainTrimDb = _gainTrimDb,
                dialogBoostDb = _dialogBoostDb,
                nightMode = FormatNightMode(_nightMode),
                earcDspMode = FormatEarcDspMode(_earcDspMode),
                tvDspGuard = AlsaControl.FormatTvDspGuardMode(_tvDspGuard)
            }, _sessionId);
            if (!string.IsNullOrEmpty(outputMode) && _playing && _audioOut.IsStarted)
            {
                ScheduleDelayedProbe("CONFIG_OUTPUT_MODE", 250);
            }
            return BuildStatus();
        }

        public object Sync(double videoTimeMs, bool? buffering, bool? paused, double? gainDb, double? rttEstimateMs)
        {
            Volatile.Write(ref _lastSyncTickMs, Environment.TickCount64);

            if (gainDb.HasValue)
            {
                _clientGainDb = Math.Clamp(gainDb.Value, 0.0, 24.0);
            }

            if (paused == true || buffering == true)
            {
                bool shouldCloseAudio = false;
                lock (_stateLock)
                {
                    if (_playing || _holdingForVideo)
                    {
                        _playing = false;
                        _buffering = buffering == true;
                        _holdingForVideo = false;
                        _pendingReplayFromLiveClock = false;
                        if (paused == true)
                        {
                            _needAlsaReassert = true;
                        }
                        _needResamplerReset = true;
                        _playWall.Reset();
                        _hasPendingComp = false;
                        _lastCompensation = 0;
                        _highDriftStreak = 0;
                        _catchUpToLiveVideo = false;
                        UpdateVideoClockAnchorLocked(videoTimeMs, resetAdvancing: true);
                        _baseWrittenPtsMs = Math.Max(0, videoTimeMs);
                        _lastWrittenEndPtsMs = _baseWrittenPtsMs;
                        _hasWrittenPts = false;
                        Monitor.PulseAll(_stateLock);
                        shouldCloseAudio = true;
                    }
                }
                if (shouldCloseAudio)
                {
                    // On explicit pause, halt read-ahead; during transient AVPlay buffering, allow ring to
                    // top up to 10 MB (yielding wlan0 once filled) so resume never starts with an empty ring.
                    _decoder.SetReadAheadPaused(true, paused == true ? 0 : 10 * 1024 * 1024);
                    _audioOut.CloseAndFlush();
                }
                _lastVideoTimeMs = videoTimeMs;
                return BuildSyncResponse(false);
            }

            if (paused == false && buffering == false && !_playing && !_eof)
            {
                Play((long)Math.Round(Math.Max(0, videoTimeMs)));
                return BuildSyncResponse(true);
            }

            double adjustedVideoMs = videoTimeMs + (rttEstimateMs.GetValueOrDefault(0) * 0.5);
            _lastVideoTimeMs = adjustedVideoMs;
            lock (_stateLock)
            {
                UpdateVideoClockAnchorLocked(adjustedVideoMs);
            }

            bool resynced = false;
            if (_holdingForVideo)
            {
                double liveVideoPlusOffset = adjustedVideoMs + _avOffsetMs;
                double remainingAheadMs = _holdTargetAudioPtsMs - liveVideoPlusOffset;
                if (remainingAheadMs <= 40.0)
                {
                    lock (_stateLock)
                    {
                        if (remainingAheadMs < -500.0)
                        {
                            _discardBeforeMs = Math.Max(0, liveVideoPlusOffset);
                            _catchUpToLiveVideo = true;
                            _catchUpStartTickMs = Environment.TickCount64;
                            _catchUpLeapfrogUsed = false;
                        }
                        else
                        {
                            _discardBeforeMs = 0;
                            _catchUpToLiveVideo = false;
                        }
                        _baseWrittenPtsMs = _holdTargetAudioPtsMs;
                        _lastWrittenEndPtsMs = _holdTargetAudioPtsMs;
                        _hasWrittenPts = false;
                        _pacedBaseFrames = 0;
                        _lastUnderruns = 0;
                        _holdingForVideo = false;
                        _highDriftStreak = 0;
                        _needResamplerReset = true;
                        _playWall.Reset();
                        Monitor.PulseAll(_stateLock);
                    }
                    _decoder.SetReadAheadPaused(false);
                }
                else if (remainingAheadMs > 6000.0 || (Environment.TickCount64 - _holdStartedTickMs) > 4500)
                {
                    long targetMs = (long)Math.Round(Math.Max(0, liveVideoPlusOffset));
                    DebugLog.RecordEvent("session", "hold_timeout_seek", new { remainingAheadMs, targetMs }, _sessionId);
                    Seek(targetMs, false);
                    _resyncCount++;
                    resynced = true;
                }
                return BuildSyncResponse(resynced);
            }

            if (_playing && !_holdingForVideo && _audioOut.IsOpen && _audioOut.IsStarted && _hasWrittenPts)
            {
                var (bufferedMs, _, _, curUr, _) = _audioOut.QueryTelemetry();
                double writtenMs = Volatile.Read(ref _lastWrittenEndPtsMs);
                double effectiveLatencyMs = DspPipelineFloorMs + Math.Max(0.0, bufferedMs);
                double audioClockMs = Math.Max(0, writtenMs - effectiveLatencyMs - _avOffsetMs);
                double driftMs = audioClockMs - adjustedVideoMs;
                _lastDriftMs = driftMs;

                lock (_diagLock)
                {
                    _syncCount++;
                    if (driftMs < _driftMinMs) _driftMinMs = driftMs;
                    if (driftMs > _driftMaxMs) _driftMaxMs = driftMs;
                    _driftSumMs += driftMs;
                    double absD = Math.Abs(driftMs);
                    if (absD > _maxAbsDriftMs) _maxAbsDriftMs = absD;
                    if (curUr > _lastObservedUnderruns)
                    {
                        _underrunIncreaseEvents++;
                        _lastObservedUnderruns = curUr;
                        DebugLog.RecordEvent("session", "underrun_delta", new { underruns = curUr, bufferedMs = Math.Round(bufferedMs, 1), driftMs = Math.Round(driftMs, 1) }, _sessionId);
                    }
                    if (DebugLog.IsDebugEnabled || (_syncCount % 20 == 0) || absD > 100.0)
                    {
                        if (_syncSamples.Count >= 250) _syncSamples.RemoveAt(0);
                        _syncSamples.Add(new
                        {
                            tsMs = Math.Max(0L, Environment.TickCount64 - _playStartTickMs),
                            vMs = Math.Round(adjustedVideoMs, 1),
                            aMs = Math.Round(audioClockMs, 1),
                            drift = Math.Round(driftMs, 1),
                            bufMs = Math.Round(bufferedMs, 1),
                            comp = _lastCompensation,
                            compRc = _resampler.LastCompensationRc,
                            ur = curUr,
                            eno = _audioOut.EnobufsCount,
                            httpKB = _decoder.HttpBufferedKB,
                            hold = _holdingForVideo
                        });
                    }
                }

                long sinceSettleMs = Math.Max(0L, Environment.TickCount64 - _settleStartTickMs);
                double absDrift = Math.Abs(driftMs);
                if (sinceSettleMs < 1000)
                {
                    // Hold native 1.0x speed during initial ~1 s hardware DSP fill transient so SYNC#1
                    // does not react to comprC2D7 ramping up with an audible +3% speed warp.
                    _highDriftStreak = 0;
                }
                else if (absDrift <= 30.0)
                {
                    _highDriftStreak = 0;
                    lock (_stateLock)
                    {
                        _pendingCompDelta = 0;
                        _pendingCompDist = 0;
                        _hasPendingComp = true;
                    }
                }
                else if (absDrift <= 800.0 || sinceSettleMs < 5000)
                {
                    _highDriftStreak = 0;
                    double maxComp = sinceSettleMs < 5000 ? 1000.0 : (absDrift > 400.0 ? 1600.0 : 1200.0);
                    int delta = (int)Math.Round(Math.Clamp(driftMs * 3.0, -maxComp, maxComp));
                    lock (_stateLock)
                    {
                        _pendingCompDelta = delta;
                        _pendingCompDist = 48000;
                        _hasPendingComp = true;
                    }
                }
                else
                {
                    _highDriftStreak++;
                    int requiredStreak = absDrift > 1500.0 ? 2 : 3;
                    if (_highDriftStreak < requiredStreak)
                    {
                        int delta = (int)Math.Round(Math.Clamp(driftMs * 3.0, -1600.0, 1600.0));
                        lock (_stateLock)
                        {
                            _pendingCompDelta = delta;
                            _pendingCompDist = 48000;
                            _hasPendingComp = true;
                        }
                    }
                    else
                    {
                        _highDriftStreak = 0;
                        if (driftMs > 800.0 && driftMs <= 6000.0)
                        {
                            // Video micro-stalled while audio pushed ahead: pause PCM feed & hold position
                            // without calling Seek(), keeping TCP stream & HTTP ring buffer intact.
                            lock (_stateLock)
                            {
                                _holdingForVideo = true;
                                _holdTargetAudioPtsMs = writtenMs;
                                _holdStartedTickMs = Environment.TickCount64;
                                _holdCount++;
                                _hasPendingComp = false;
                                _lastCompensation = 0;
                                _needResamplerReset = true;
                                _hasWrittenPts = false;
                                _pacedBaseFrames = 0;
                                _lastUnderruns = 0;
                                _playWall.Reset();
                                Monitor.PulseAll(_stateLock);
                            }
                            _decoder.SetReadAheadPaused(true, 12 * 1024 * 1024);
                            _audioOut.CloseAndFlush();
                            DebugLog.RecordEvent("session", "hold_start", new { driftMs = Math.Round(driftMs, 1), targetPtsMs = Math.Round(writtenMs, 1) }, _sessionId);
                        }
                        else if (driftMs < -800.0 && driftMs > -12000.0)
                        {
                            FastForwardCatchUp(adjustedVideoMs);
                            _resyncCount++;
                            resynced = true;
                            DebugLog.RecordEvent("session", "resync_ff", new { driftMs = Math.Round(driftMs, 1), resyncCount = _resyncCount }, _sessionId);
                        }
                        else
                        {
                            long targetMs = (long)Math.Round(Math.Max(0, adjustedVideoMs + _avOffsetMs));
                            Seek(targetMs, false);
                            _resyncCount++;
                            resynced = true;
                            DebugLog.RecordEvent("session", "resync_seek", new { driftMs = Math.Round(driftMs, 1), targetMs, resyncCount = _resyncCount }, _sessionId);
                        }
                    }
                }
            }

            return BuildSyncResponse(resynced);
        }

        private bool WaitForHttpPrebuffer()
        {
            _decoder.PrewarmStreaming();
            // Right after a multi-second GOP catch-up skip, the HTTP ring can be nearly empty (~0 KB),
            // causing immediate UnderFlw!!! + AV_SYNC(UNLOCK) on FirstFeed. Build a >= 6 MB cushion
            // (capped at 500 ms) BEFORE decoding the first batch or opening DEC1.
            if (_decoder.IsHttpStream &&
                !_decoder.IsHttpRingEof &&
                (_decoder.HttpTotalLength < 0 || _decoder.HttpTotalLength >= 4 * 1024 * 1024) &&
                _decoder.HttpBufferedKB < 2048)
            {
                long deadline = Environment.TickCount64 + 500;
                while (!_stopRequested && !_disposed && _playing && !_holdingForVideo &&
                       !_decoder.IsHttpRingEof &&
                       _decoder.HttpBufferedKB < 6144 &&
                       Environment.TickCount64 < deadline)
                {
                    Thread.Sleep(20);
                }
                if (_stopRequested || _disposed || !_playing || _holdingForVideo) return false;
            }
            return true;
        }

        private bool EnsureAlsaRouteReady()
        {
            if (_needAlsaReassert || !AlsaControl.IsRouteActive || AlsaControl.HasOutputRouteChangedFast())
            {
                AlsaControl.ActivateDec1(!_stereoDownmix, _tvDspGuard, CurrentEffectiveDsp.IsBitExact);
                _needAlsaReassert = false;
            }
            return !_stopRequested && !_disposed && _playing && !_holdingForVideo;
        }

        private bool EnsureAudioOutOpenForPlayback(bool allowHttpPrebuffer)
        {
            int targetCh = DesiredOutChannels();
            if (_audioOut.IsOpen)
            {
                if (!NeedsAudioOutReopenForChannels(true, _audioOut.Channels, targetCh)) return true;
                _audioOut.CloseAndFlush();
                _hasWrittenPts = false;
                _pacedBaseFrames = 0;
                _lastUnderruns = 0;
                _highDriftStreak = 0;
                _playWall.Reset();
            }

            if (allowHttpPrebuffer && !WaitForHttpPrebuffer())
            {
                return false;
            }
            if (!EnsureAlsaRouteReady())
            {
                return false;
            }
            _audioOut.Open(targetCh);
            _pacedBaseFrames = 0;
            _lastUnderruns = 0;
            if (_stopRequested || _disposed || !_playing || _holdingForVideo)
            {
                _audioOut.CloseAndFlush();
                return false;
            }
            return true;
        }

        private void DecodeAndFeedLoop()
        {
            while (!_stopRequested && !_disposed)
            {
                bool shouldCloseIdleAudio = false;
                bool shouldPreSeek = false;
                lock (_stateLock)
                {
                    if (_stopRequested || _disposed) break;
                    if (!_playing || _holdingForVideo || _eof)
                    {
                        if (_audioOut.IsOpen)
                        {
                            shouldCloseIdleAudio = true;
                        }
                        else if (_preSeekActive && !_playing && !_holdingForVideo && !_eof)
                        {
                            shouldPreSeek = true;
                        }
                        else
                        {
                            Monitor.Wait(_stateLock, 40);
                            continue;
                        }
                    }
                }
                if (shouldCloseIdleAudio)
                {
                    lock (_ioLock)
                    {
                        if (!_playing || _holdingForVideo || _eof)
                        {
                            _audioOut.CloseAndFlush();
                        }
                    }
                    continue;
                }
                if (shouldPreSeek)
                {
                    long preSeekGen = Volatile.Read(ref _preSeekGen);
                    if (_preSeekPendingDemuxSeek)
                    {
                        try
                        {
                            lock (_ioLock)
                            {
                                if (_preSeekActive && _preSeekPendingDemuxSeek && preSeekGen == Volatile.Read(ref _preSeekGen) &&
                                    !_playing && !_holdingForVideo && !_eof && !_stopRequested && !_disposed && !_audioOut.IsOpen)
                                {
                                    _preSeekPendingDemuxSeek = false;
                                    long target = _preSeekTargetMs;
                                    bool reusePos = !_decoder.HasDecodedSinceSeek && Math.Abs(_lastSeekTargetMs - target) <= 250;
                                    if (!reusePos)
                                    {
                                        _decoder.Seek(target, allowForwardCue: false);
                                        _lastSeekTargetMs = target;
                                    }
                                    _pcmHistory.Clear();
                                    _resampler.Reset();
                                    _decoder.SetReadAheadPaused(true, 8 * 1024 * 1024, gentlePacing: false);
                                    _decoder.PrewarmStreaming();
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            _preSeekActive = false;
                            _preSeekPendingDemuxSeek = false;
                            DebugLog.RecordEvent("session", "preseek_demux_error", new { error = DebugLog.RedactString(ex.Message) }, _sessionId);
                            continue;
                        }
                    }
                    while (_preSeekActive && preSeekGen == Volatile.Read(ref _preSeekGen) &&
                           !_playing && !_holdingForVideo && !_stopRequested && !_disposed &&
                           _decoder.IsHttpStream && !_decoder.IsHttpRingEof && _decoder.HttpBufferedKB < 512)
                    {
                        Thread.Sleep(15);
                    }
                    if (!_preSeekActive || preSeekGen != Volatile.Read(ref _preSeekGen) ||
                        _playing || _holdingForVideo || _stopRequested || _disposed)
                    {
                        continue;
                    }
                    try
                    {
                        lock (_ioLock)
                        {
                            if (!_preSeekActive || preSeekGen != Volatile.Read(ref _preSeekGen) ||
                                _playing || _holdingForVideo || _eof || _stopRequested || _disposed || _audioOut.IsOpen)
                            {
                                continue;
                            }
                            int outCh = DesiredOutChannels();
                            double preSeekDiscardMs = Math.Max(0, _preSeekTargetMs - 1000);
                            double preSeekStopEndMs = _preSeekTargetMs + 1000;
                            int preSeekChunks = 0;
                            const int maxPreSeekChunks = 250;
                            while (_preSeekActive && preSeekGen == Volatile.Read(ref _preSeekGen) &&
                                   !_playing && !_holdingForVideo && !_eof && !_stopRequested && !_disposed && !_audioOut.IsOpen &&
                                   preSeekChunks < maxPreSeekChunks)
                            {
                                if (_pcmHistory.Count > 0 && _pcmHistory.NewestEndPtsMs >= preSeekStopEndMs)
                                {
                                    _preSeekActive = false;
                                    break;
                                }
                                if (_decoder.IsHttpStream && !_decoder.IsHttpRingEof && _decoder.HttpBufferedKB < 256)
                                {
                                    break;
                                }
                                bool produced = _decoder.DecodeNext(
                                    _resampler,
                                    _stereoDownmix,
                                    outCh,
                                    CurrentEffectiveDsp,
                                    preSeekDiscardMs,
                                    (buf, bytes, outSamples, framePtsMs, frameEndPtsMs) =>
                                    {
                                        _pcmHistory.Append(buf, 0, bytes, framePtsMs, frameEndPtsMs, outCh, _stereoDownmix);
                                    },
                                    null,
                                    () => !_preSeekActive || preSeekGen != Volatile.Read(ref _preSeekGen) ||
                                          _playing || _holdingForVideo || _stopRequested || _disposed ||
                                          (_decoder.IsHttpStream && !_decoder.IsHttpRingEof && _decoder.HttpBufferedKB < 256),
                                    PpiAudioOut.ChunkFrames);
                                preSeekChunks++;
                                if (!produced)
                                {
                                    if (_decoder.IsEof)
                                    {
                                        _eof = true;
                                        _preSeekActive = false;
                                    }
                                    break;
                                }
                            }
                            if (preSeekChunks >= maxPreSeekChunks ||
                                (_pcmHistory.Count > 0 && _pcmHistory.NewestEndPtsMs >= preSeekStopEndMs))
                            {
                                _preSeekActive = false;
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        _preSeekActive = false;
                        DebugLog.RecordEvent("session", "preseek_error", new { error = DebugLog.RedactString(ex.Message) }, _sessionId);
                    }
                    continue;
                }

                try
                {
                    lock (_ioLock)
                    {
                        if (_stopRequested || _disposed || !_playing || _holdingForVideo || _eof) continue;
                        if (TripDeadmanIfExpiredLocked()) continue;
                        bool doResetResampler = false;
                        lock (_stateLock)
                        {
                            if (_needResamplerReset)
                            {
                                _needResamplerReset = false;
                                doResetResampler = true;
                            }
                        }
                        if (doResetResampler)
                        {
                            _resampler.Reset();
                        }

                        // Two-gate buffer pacing once DEC1 is open and actively draining; skip telemetry while
                        // catching up or pre-filling before ppi_mm_audioout_start() so startup fills cleanly at full speed.
                        if (_audioOut.IsOpen && _audioOut.IsStarted && _hasWrittenPts)
                        {
                            var (bufMs, _, _, curUnderruns, _) = _audioOut.QueryTelemetry();
                            double writtenDurMs = (_audioOut.WrittenFrames - _pacedBaseFrames) * 1000.0 / PpiAudioOut.SampleRate;
                            double wallElapsedMs = _playWall.IsRunning ? _playWall.Elapsed.TotalMilliseconds : 0.0;
                            if (curUnderruns > _lastUnderruns || (writtenDurMs - wallElapsedMs) < -50.0)
                            {
                                _lastUnderruns = curUnderruns;
                                _pacedBaseFrames = _audioOut.WrittenFrames;
                                _playWall.Restart();
                                writtenDurMs = 0.0;
                                wallElapsedMs = 0.0;
                            }
                            else if (wallElapsedMs >= 1000.0 && (writtenDurMs - wallElapsedMs) > 560.0)
                            {
                                // Hardware DEC1 PLL / swr compensation can outpace Stopwatch over minutes;
                                // re-anchor wall pacing after >= 1 s so clock skew NEVER starves comprC2D7
                                // down to dev[7] buffer empty!
                                long leadFrames = (long)((DspPipelineFloorMs + Math.Max(0.0, bufMs)) * PpiAudioOut.SampleRate / 1000.0);
                                _pacedBaseFrames = Math.Max(0L, _audioOut.WrittenFrames - leadFrames);
                                _playWall.Restart();
                                writtenDurMs = (_audioOut.WrittenFrames - _pacedBaseFrames) * 1000.0 / PpiAudioOut.SampleRate;
                                wallElapsedMs = 0.0;
                            }
                            double targetBufMs = Math.Min(220.0, Math.Max(140.0, _audioOut.BufferCapacityMs - 30.0));
                            if (bufMs > targetBufMs || (writtenDurMs - wallElapsedMs) > MaxWriteAheadMs)
                            {
                                Thread.Sleep(10);
                                continue;
                            }
                        }

                        // Resume directly from RAM PCM history after Pause() or brief AVPlay buffering blip:
                        // avoids 560 ms silence and backward HTTP seek/ring teardown.
                        if (_pendingReplayFromLiveClock)
                        {
                            _pendingReplayFromLiveClock = false;
                            if (!EnsureAudioOutOpenForPlayback(allowHttpPrebuffer: false)) continue;
                            double liveNow = ComputeLiveDiscardBeforeMs();
                            if (_pcmHistory.TryStageReplay(liveNow, DesiredOutChannels(), _stereoDownmix))
                            {
                                _discardBeforeMs = 0;
                                _catchUpToLiveVideo = false;
                            }
                        }

                        if (_pcmHistory.HasReplayPending)
                        {
                            if (!EnsureAudioOutOpenForPlayback(allowHttpPrebuffer: false)) continue;
                            if (_pcmHistory.TryDequeueReplay(out byte[] replayBuf, out int replayBytes, out double replayPtsMs, out double replayEndPtsMs))
                            {
                                bool firstFrame = !_hasWrittenPts;
                                if (firstFrame)
                                {
                                    _pcmHistoryReplayHits++;
                                    _baseWrittenPtsMs = replayPtsMs;
                                    _pacedBaseFrames = _audioOut.WrittenFrames;
                                    _settleStartTickMs = Environment.TickCount64;
                                    _playWall.Restart();
                                    long resumeLatencyMs = _playStartTickMs > 0 ? Math.Max(0, Environment.TickCount64 - _playStartTickMs) : 0;
                                    if (_firstFrameLatencyMs < 0 && _playStartTickMs > 0)
                                    {
                                        _firstFrameLatencyMs = resumeLatencyMs;
                                    }
                                    DebugLog.RecordEvent("session", "first_frame_replay", new
                                    {
                                        framePtsMs = Math.Round(replayPtsMs, 1),
                                        outCh = _audioOut.Channels,
                                        bytes = replayBytes,
                                        resumeLatencyMs,
                                        latencyMs = _firstFrameLatencyMs,
                                        httpBufKB = _decoder.HttpBufferedKB
                                    }, _sessionId);
                                }
                                SampleOutputPeaks(replayBuf, replayBytes, _audioOut.Channels);
                                if (_audioOut.WriteBlocking(replayBuf, 0, replayBytes, () => _stopRequested || _disposed || !_playing || _holdingForVideo || IsSyncDeadmanExpired()))
                                {
                                    Volatile.Write(ref _lastWrittenEndPtsMs, replayEndPtsMs);
                                    if (firstFrame)
                                    {
                                        _hasWrittenPts = true;
                                        ScheduleLivePlaybackProbeIfNeeded();
                                    }
                                }
                                TripDeadmanIfExpiredLocked();
                                continue;
                            }
                        }

                        bool applyComp = false;
                        int compDelta = 0;
                        int compDist = 0;
                        lock (_stateLock)
                        {
                            if (_hasPendingComp)
                            {
                                applyComp = true;
                                compDelta = _pendingCompDelta;
                                compDist = _pendingCompDist;
                                _hasPendingComp = false;
                            }
                        }
                        if (applyComp)
                        {
                            _resampler.SetCompensation(compDelta, compDist);
                            _lastCompensation = _resampler.CurrentCompensationDelta;
                        }

                        // Before decoding the very first pre-start batch, complete HTTP prebuffer (~0-500 ms)
                        // and ALSA DEC1 routing (~80 ms) while comprC2D7 is still CLOSED so DEC1 never sits
                        // open & empty waiting for FirstFeed (eliminates 215-473 ms dev[7] buffer empty stalls).
                        if (!_audioOut.IsOpen && !_hasWrittenPts)
                        {
                            if (!WaitForHttpPrebuffer()) continue;
                            if (!EnsureAlsaRouteReady()) continue;
                        }
                        if (TripDeadmanIfExpiredLocked()) continue;

                        double discardBefore = _discardBeforeMs;
                        Func<double>? liveDiscardFn = _catchUpToLiveVideo ? ComputeLiveDiscardBeforeMs : null;
                        bool jumpedTooFarAhead = false;
                        bool needLeapfrog = false;
                        double retrySeekTargetMs = 0;
                        int outCh = DesiredOutChannels();
                        // Coalesce small-frame codecs (TrueHD = 40 samples = 960 B / 0.83 ms) into full DEC1 fragments:
                        // PreStartFrames (7168 frames = 7 fragments = 149.3 ms) before ppi_mm_audioout_start() so one
                        // single WriteBlocking delivers FirstFeed AND triggers MCH PCM Renderer Start immediately,
                        // and 1024 samples (1 fragment = 21.3 ms = 16 exact 64-frame DRC blocks) in steady state.
                        int minBatchSamples = (!_audioOut.IsStarted)
                            ? PpiAudioOut.PreStartFramesForChannels(outCh)
                            : PpiAudioOut.ChunkFrames;
                        bool got = _decoder.DecodeNext(
                            _resampler,
                            _stereoDownmix,
                            outCh,
                            CurrentEffectiveDsp,
                            discardBefore,
                            (buf, bytes, outSamples, framePtsMs, frameEndPtsMs) =>
                            {
                                if (jumpedTooFarAhead || _stopRequested || _disposed || !_playing || _holdingForVideo || IsSyncDeadmanExpired()) return;
                                bool firstFrame = !_hasWrittenPts;
                                if (firstFrame && _catchUpToLiveVideo)
                                {
                                    // Wait for live video alignment BEFORE opening comprC2D7 so DEC1 never sits
                                    // open with 0 bytes queued.
                                    while (!_stopRequested && !_disposed && _playing && !_holdingForVideo)
                                    {
                                        double liveTargetMs = ComputeLiveDiscardBeforeMs();
                                        double aheadMs = framePtsMs - liveTargetMs;
                                        if (aheadMs <= 20.0) break;
                                        if (aheadMs > 800.0)
                                        {
                                            // Decoder landed >800 ms ahead of AVPlay's settled keyframe;
                                            // immediately seek backward instead of stalling audio in silence.
                                            jumpedTooFarAhead = true;
                                            retrySeekTargetMs = Math.Max(0, liveTargetMs);
                                            return;
                                        }
                                        Thread.Sleep((int)Math.Min(20, Math.Ceiling(aheadMs)));
                                    }
                                    if (_stopRequested || _disposed || !_playing || _holdingForVideo) return;
                                }
                                _discardBeforeMs = 0;
                                _catchUpToLiveVideo = false;
                                if (IsSyncDeadmanExpired()) return;
                                if (!_audioOut.IsOpen || NeedsAudioOutReopenForChannels(true, _audioOut.Channels, outCh))
                                {
                                    if (!EnsureAudioOutOpenForPlayback(allowHttpPrebuffer: false)) return;
                                    firstFrame = !_hasWrittenPts;
                                }
                                if (firstFrame)
                                {
                                    _baseWrittenPtsMs = framePtsMs;
                                    _pacedBaseFrames = _audioOut.WrittenFrames;
                                    _settleStartTickMs = Environment.TickCount64;
                                    _playWall.Restart();
                                    long resumeLatencyMs = _playStartTickMs > 0 ? Math.Max(0, Environment.TickCount64 - _playStartTickMs) : 0;
                                    if (_firstFrameLatencyMs < 0 && _playStartTickMs > 0)
                                    {
                                        _firstFrameLatencyMs = resumeLatencyMs;
                                    }
                                    DebugLog.RecordEvent("session", "first_frame", new
                                    {
                                        framePtsMs = Math.Round(framePtsMs, 1),
                                        outCh,
                                        bytes,
                                        resumeLatencyMs,
                                        latencyMs = _firstFrameLatencyMs,
                                        httpBufKB = _decoder.HttpBufferedKB
                                    }, _sessionId);
                                }
                                SampleOutputPeaks(buf, bytes, outCh);
                                if (_audioOut.WriteBlocking(buf, 0, bytes, () => _stopRequested || _disposed || !_playing || _holdingForVideo || IsSyncDeadmanExpired()))
                                {
                                    _pcmHistory.Append(buf, 0, bytes, framePtsMs, frameEndPtsMs, outCh, _stereoDownmix);
                                    Volatile.Write(ref _lastWrittenEndPtsMs, frameEndPtsMs);
                                    if (firstFrame)
                                    {
                                        _hasWrittenPts = true;
                                        ScheduleLivePlaybackProbeIfNeeded();
                                    }
                                }
                            },
                            liveDiscardFn,
                            () =>
                            {
                                if (_stopRequested || _disposed || !_playing || _holdingForVideo || IsSyncDeadmanExpired()) return true;
                                if (_catchUpToLiveVideo && !_catchUpLeapfrogUsed &&
                                    (Environment.TickCount64 - _catchUpStartTickMs) > 2500 &&
                                    _decoder.HasCurrentPts)
                                {
                                    double gap = ComputeLiveDiscardBeforeMs() - _decoder.CurrentPtsMs;
                                    if (gap > 1500.0)
                                    {
                                        needLeapfrog = true;
                                        return true;
                                    }
                                }
                                return false;
                            },
                            minBatchSamples);

                        if (TripDeadmanIfExpiredLocked()) continue;

                        if (needLeapfrog && !_stopRequested && !_disposed && _playing && !_holdingForVideo)
                        {
                            _catchUpLeapfrogUsed = true;
                            _leapfrogCount++;
                            double liveTargetMs = ComputeLiveDiscardBeforeMs();
                            double minFwdMs = _decoder.CurrentPtsMs + 500.0;
                            DebugLog.RecordEvent("session", "leapfrog", new { liveTargetMs = Math.Round(liveTargetMs, 1), minFwdMs = Math.Round(minFwdMs, 1) }, _sessionId);
                            if (_decoder.Seek((long)Math.Round(liveTargetMs), allowForwardCue: true, minForwardPtsMs: minFwdMs))
                            {
                                _pcmHistory.Clear();
                                _resampler.Reset();
                                _lastCompensation = 0;
                            }
                            continue;
                        }

                        if (jumpedTooFarAhead && !_stopRequested && !_disposed && _playing && !_holdingForVideo)
                        {
                            _jumpedTooFarCount++;
                            DebugLog.RecordEvent("session", "jumped_too_far", new { retrySeekTargetMs = Math.Round(retrySeekTargetMs, 1) }, _sessionId);
                            _audioOut.CloseAndFlush();
                            _pcmHistory.Clear();
                            _resampler.Reset();
                            _decoder.Seek((long)Math.Round(retrySeekTargetMs), allowForwardCue: false);
                            continue;
                        }

                        if (!got && _decoder.IsEof && _playing && !_holdingForVideo)
                        {
                            DebugLog.RecordEvent("session", "eof_drain", null, _sessionId);
                            _audioOut.DrainEof(() => _stopRequested || _disposed || !_playing || _holdingForVideo);
                            _eof = true;
                            _playing = false;
                        }
                    }
                }
                catch (Exception ex)
                {
                    _lastError = ex.Message;
                    _playing = false;
                    DebugLog.RecordEvent("session", "worker_error", new { error = DebugLog.RedactString(ex.Message) }, _sessionId);
                    DebugLog.PersistLastSessionSummary(BuildDebugSummary("worker-error"));
                    Thread.Sleep(50);
                }
            }
        }

        private void UpdateVideoClockAnchorLocked(double videoMs, bool resetAdvancing = false)
        {
            double clamped = Math.Max(0, videoMs);
            long now = Environment.TickCount64;
            if (resetAdvancing)
            {
                _videoAdvancing = true;
                _videoClockAnchorMs = clamped;
                _videoClockAnchorTickMs = now;
                _prevVideoTimeMs = clamped;
                return;
            }
            if (clamped > _videoClockAnchorMs + 20.0 || clamped < _videoClockAnchorMs - 20.0)
            {
                _videoAdvancing = true;
                _videoClockAnchorMs = clamped;
                _videoClockAnchorTickMs = now;
            }
            else if ((now - _videoClockAnchorTickMs) >= 350)
            {
                _videoAdvancing = false;
            }
            _prevVideoTimeMs = clamped;
        }

        private double ComputeLiveDiscardBeforeMs()
        {
            lock (_stateLock)
            {
                if (!_catchUpToLiveVideo)
                {
                    return _discardBeforeMs;
                }
                long rawElapsed = Math.Max(0L, Environment.TickCount64 - _videoClockAnchorTickMs);
                long elapsed = _videoAdvancing ? Math.Min(rawElapsed, 650L) : 0L;
                // MaxWriteAheadMs (~260 ms) fills the ~240 ms amp DSP FIFO immediately on burst
                // start, so the first PCM frame should target live video (not +240 ms again)
                // to keep audioClockMs = writtenMs - 240 ms aligned at ~0 ms drift.
                return Math.Max(0, _videoClockAnchorMs + elapsed + _avOffsetMs);
            }
        }

        internal static int DesiredOutChannelsFor(int trackChannels, bool stereoDownmix) =>
            (!stereoDownmix && trackChannels > 6) ? 8 : 6;

        internal static bool NeedsAudioOutReopenForChannels(bool isOpen, int openChannels, int desiredChannels) =>
            isOpen && openChannels != desiredChannels;

        internal static bool NeedsAudioOutReopenForOutputModeChange(bool isOpen, int openChannels, int desiredChannels, bool earcActive) =>
            NeedsAudioOutReopenForChannels(isOpen, openChannels, desiredChannels) || (isOpen && earcActive);

        private int DesiredOutChannels()
        {
            var t = _decoder.ActiveTrack;
            return DesiredOutChannelsFor(t != null ? t.Channels : 0, _stereoDownmix);
        }

        private double CurrentEstimatedAudioMsLocked()
        {
            if (!_audioOut.IsOpen || !_hasWrittenPts) return _baseWrittenPtsMs;
            var (bufMs, _, _, _, _) = _audioOut.QueryTelemetry();
            double effectiveLatencyMs = DspPipelineFloorMs + Math.Max(0.0, bufMs);
            return Math.Max(0, Volatile.Read(ref _lastWrittenEndPtsMs) - effectiveLatencyMs - _avOffsetMs);
        }

        public object BuildStatus() => BuildSyncResponse(false);

        private object BuildSyncResponse(bool resynced)
        {
            var (bufMs, bufFrames, _, underruns, _) = _audioOut.QueryTelemetry();
            double writtenMs = Volatile.Read(ref _lastWrittenEndPtsMs);
            double effectiveLatencyMs = DspPipelineFloorMs + Math.Max(0.0, bufMs);
            double audioClockMs = _hasWrittenPts ? Math.Max(0, writtenMs - effectiveLatencyMs - _avOffsetMs) : _baseWrittenPtsMs;
            string state = _disposed ? "STOPPED" : (_eof ? "EOS" : (_buffering ? "BUFFERING" : (_playing ? "PLAYING" : "PAUSED")));

            var eff = CurrentEffectiveDsp;
            return new
            {
                ok = true,
                sessionId = _sessionId,
                state,
                track = _decoder.ActiveTrack != null ? FormatTrack(_decoder.ActiveTrack) : null,
                outputFormat = new { sampleRate = PpiAudioOut.SampleRate, bitDepth = PpiAudioOut.BitDepth, channels = DesiredOutChannels(), mode = _stereoDownmix ? "stereo-downmix" : "auto-mch" },
                audioClockMs = Math.Round(audioClockMs, 2),
                videoClockMs = Math.Round(_lastVideoTimeMs, 2),
                driftMs = Math.Round(_lastDriftMs, 2),
                compensation = _lastCompensation,
                compRc = _resampler.LastCompensationRc,
                bufferedFrames = bufFrames,
                bufferedMs = Math.Round(bufMs, 2),
                bufferCapMs = Math.Round(_audioOut.BufferCapacityMs, 1),
                fragments = _audioOut.ConfiguredFragments,
                maxBufBytes = _audioOut.MaxBufferBytes,
                underruns,
                enobufs = _audioOut.EnobufsCount,
                resyncCount = _resyncCount,
                resynced,
                holding = _holdingForVideo,
                holdCount = _holdCount,
                avOffsetMs = _avOffsetMs,
                gainDb = _clientGainDb,
                gainTrimDb = _gainTrimDb,
                baselineGainDb = CurrentBaselineGainDb,
                effectiveGainDb = eff.GainDb,
                dialogBoostDb = _dialogBoostDb,
                nightMode = FormatNightMode(_nightMode),
                earcDspMode = FormatEarcDspMode(_earcDspMode),
                earcActive = AlsaControl.IsEarcActive,
                arcActive = AlsaControl.IsArcActive,
                speakerSelection = AlsaControl.SpeakerSelection,
                externalAudioActive = AlsaControl.IsExternalAudioActive,
                tvDspGuard = AlsaControl.FormatTvDspGuardMode(_tvDspGuard),
                tvDspGuardEngaged = AlsaControl.IsTvDspGuardEngaged,
                standaloneTvSpeakers = AlsaControl.IsStandaloneTvSpeakers,
                effectiveDialogBoostDb = eff.DialogBoostDb,
                effectiveNightMode = FormatNightMode(eff.NightMode),
                bitExactActive = eff.IsBitExact,
                decodedPtsMs = Math.Round(_decoder.CurrentPtsMs, 1),
                discardBeforeMs = Math.Round(_discardBeforeMs, 1),
                catchUp = _catchUpToLiveVideo,
                httpBytesMB = Math.Round(_decoder.HttpBytesRead / 1048576.0, 2),
                httpReqs = _decoder.HttpRequestCount,
                httpBufKB = _decoder.HttpBufferedKB,
                lastError = _lastError
            };
        }

        public static object FormatTrack(TrackInfo t) => new
        {
            streamIndex = t.StreamIndex,
            audioOrdinal = t.AudioOrdinal,
            codecId = t.CodecId,
            codecName = t.CodecName,
            codecFamily = t.CodecFamily,
            sampleRate = t.SampleRate,
            channels = t.Channels,
            channelLayout = t.ChannelLayout,
            language = t.Language,
            title = t.Title,
            initialPadding = t.InitialPadding,
            durationMs = Math.Round(t.DurationMs, 1),
            bridgeEligible = t.BridgeEligible,
            bridgeReason = t.BridgeReason
        };

        private void SampleOutputPeaks(byte[] buf, int byteCount, int channels)
        {
            if (channels <= 0 || channels > 8 || byteCount < channels * 3) return;
            int frameBytes = channels * 3;
            int totalFrames = byteCount / frameBytes;
            if (totalFrames <= 0) return;
            int step = Math.Max(1, totalFrames / 16);
            Span<int> localMax = stackalloc int[8];
            bool anyNonZero = false;
            for (int f = 0; f < totalFrames; f += step)
            {
                int baseOff = f * frameBytes;
                for (int ch = 0; ch < channels; ch++)
                {
                    int off = baseOff + ch * 3;
                    int raw = buf[off] | (buf[off + 1] << 8) | (buf[off + 2] << 16);
                    if ((raw & 0x800000) != 0) raw |= unchecked((int)0xFF000000);
                    int abs = raw < 0 ? (raw == int.MinValue ? 8388608 : -raw) : raw;
                    if (abs > 0) anyNonZero = true;
                    if (abs > localMax[ch]) localMax[ch] = abs;
                }
            }
            lock (_diagLock)
            {
                _peakSampledChunks++;
                if (anyNonZero) _nonZeroChunks++;
                for (int ch = 0; ch < channels; ch++)
                {
                    if (localMax[ch] > _chPeakAbs[ch]) _chPeakAbs[ch] = localMax[ch];
                }
            }
        }

        private double[] GetChannelPeaksDb()
        {
            var res = new double[8];
            lock (_diagLock)
            {
                for (int i = 0; i < 8; i++)
                {
                    int pk = _chPeakAbs[i];
                    res[i] = pk <= 0 ? -144.0 : Math.Round(20.0 * Math.Log10(pk / 8388608.0), 1);
                }
            }
            return res;
        }

        private void CancelLiveProbe()
        {
            CancellationTokenSource? cts;
            lock (_diagLock)
            {
                cts = _liveProbeCts;
                _liveProbeCts = null;
            }
            try { cts?.Cancel(); } catch { }
            try { cts?.Dispose(); } catch { }
        }

        private void ScheduleLivePlaybackProbeIfNeeded()
        {
            if (_liveProbeScheduled || _disposed) return;
            _liveProbeScheduled = true;
            ScheduleDelayedProbe("T2_LIVE_PLAYING", 2500);
        }

        private void ScheduleDelayedProbe(string tag, int delayMs)
        {
            if (_disposed) return;
            var cts = new CancellationTokenSource();
            lock (_diagLock)
            {
                var prev = _liveProbeCts;
                _liveProbeCts = cts;
                try { prev?.Cancel(); } catch { }
                try { prev?.Dispose(); } catch { }
            }
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(delayMs, cts.Token).ConfigureAwait(false);
                    if (_disposed || cts.IsCancellationRequested || !_playing || !_audioOut.IsStarted) return;
                    var alsaSnap = AlsaControl.CapturePlaybackDiagnosticSnapshot(tag);
                    var dmesgSnap = DebugLog.CaptureKernelAudioDmesg(100);
                    var entry = new
                    {
                        tag,
                        tsUtc = DateTime.UtcNow.ToString("O"),
                        uptimeSec = DebugLog.ReadProcUptimeSec(),
                        sessionStatus = BuildStatus(),
                        alsa = alsaSnap,
                        dmesg = dmesgSnap
                    };
                    lock (_diagLock)
                    {
                        if (_liveSnapshots.Count >= 6) _liveSnapshots.RemoveAt(0);
                        _liveSnapshots.Add(entry);
                    }
                    DebugLog.RecordEvent("probe", "live_snapshot", new { tag }, _sessionId);
                    DebugLog.PersistLastSessionSummary(BuildDebugSummary("live-" + tag));
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    DebugLog.RecordEvent("probe", "live_snapshot_error", new { tag, error = DebugLog.RedactString(ex.Message) }, _sessionId);
                }
            });
        }

        public object CaptureManualLiveSnapshot(string? label)
        {
            string tag = string.IsNullOrWhiteSpace(label) ? "MANUAL_LIVE" : label.Trim();
            var alsaSnap = AlsaControl.CapturePlaybackDiagnosticSnapshot(tag);
            var dmesgSnap = DebugLog.CaptureKernelAudioDmesg(120);
            var entry = new
            {
                tag,
                tsUtc = DateTime.UtcNow.ToString("O"),
                uptimeSec = DebugLog.ReadProcUptimeSec(),
                sessionStatus = BuildStatus(),
                alsa = alsaSnap,
                dmesg = dmesgSnap
            };
            lock (_diagLock)
            {
                if (_liveSnapshots.Count >= 6) _liveSnapshots.RemoveAt(0);
                _liveSnapshots.Add(entry);
            }
            DebugLog.RecordEvent("probe", "manual_snapshot", new { tag }, _sessionId);
            DebugLog.PersistLastSessionSummary(BuildDebugSummary("manual-" + tag));
            return entry;
        }

        public object BuildDebugSummary(string reason, object? preDisposeDecoder = null, object? preDisposeResampler = null, object? preDisposeAudioOut = null)
        {
            object statusSnap = BuildStatus();
            double[] peaks = GetChannelPeaksDb();
            long syncCount;
            double driftMin, driftMax, driftAvg, maxAbsDrift;
            long urInc, peakChunks, nonZeroChunks;
            object[] samples;
            object[] snapshots;
            object? t3;
            lock (_diagLock)
            {
                syncCount = _syncCount;
                driftMin = _syncCount > 0 && _driftMinMs != double.MaxValue ? Math.Round(_driftMinMs, 2) : 0.0;
                driftMax = _syncCount > 0 && _driftMaxMs != double.MinValue ? Math.Round(_driftMaxMs, 2) : 0.0;
                driftAvg = _syncCount > 0 ? Math.Round(_driftSumMs / _syncCount, 2) : 0.0;
                maxAbsDrift = Math.Round(_maxAbsDriftMs, 2);
                urInc = _underrunIncreaseEvents;
                peakChunks = _peakSampledChunks;
                nonZeroChunks = _nonZeroChunks;
                samples = _syncSamples.ToArray();
                snapshots = _liveSnapshots.ToArray();
                t3 = _t3AfterRestore;
            }
            return new
            {
                sessionId = _sessionId,
                reason,
                openedAtUtc = _openedAtUtc,
                capturedAtUtc = DateTime.UtcNow.ToString("O"),
                uptimeSec = DebugLog.ReadProcUptimeSec(),
                firstFrameLatencyMs = _firstFrameLatencyMs,
                counters = new
                {
                    leapfrogCount = _leapfrogCount,
                    jumpedTooFarCount = _jumpedTooFarCount,
                    fastForwardCatchUpCount = _fastForwardCatchUpCount,
                    pcmHistoryReplayHits = _pcmHistoryReplayHits,
                    resyncCount = _resyncCount,
                    holdCount = _holdCount
                },
                syncStats = new
                {
                    syncCount,
                    driftMinMs = driftMin,
                    driftMaxMs = driftMax,
                    driftAvgMs = driftAvg,
                    maxAbsDriftMs = maxAbsDrift,
                    underrunIncreaseEvents = urInc
                },
                pcmPeaks = new
                {
                    sampledChunks = peakChunks,
                    nonZeroChunks,
                    channelsDb = peaks
                },
                status = statusSnap,
                decoder = preDisposeDecoder ?? _decoder.GetDebugInfo(),
                resampler = preDisposeResampler ?? _resampler.GetDebugInfo(),
                audioOut = preDisposeAudioOut ?? _audioOut.GetDebugInfo(),
                alsa = AlsaControl.GetDebugSummary(),
                t3AfterRestore = t3,
                liveSnapshots = snapshots,
                syncSamples = samples,
                lastError = _lastError
            };
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _stopRequested = true;
            _playing = false;
            CancelPreSeek();
            AlsaControl.CancelTvDspWarmup();
            CancelLiveProbe();
            _decoder.CancelNetwork();
            lock (_stateLock)
            {
                Monitor.PulseAll(_stateLock);
            }
            if (_worker != null && _worker.IsAlive)
            {
                _worker.Join(1500);
            }
            object? preDec = null;
            object? preRes = null;
            object? preOut = null;
            lock (_ioLock)
            {
                try { preDec = _decoder.GetDebugInfo(); } catch { }
                try { preRes = _resampler.GetDebugInfo(); } catch { }
                try { preOut = _audioOut.GetDebugInfo(); } catch { }
                _pcmHistory.Release();
                _audioOut.Dispose();
                _resampler.Dispose();
                _decoder.Dispose();
            }
            if (AlsaControl.IsRouteActive || AlsaControl.IsTvDspGuardEngaged || AlsaControl.IsTvDspDirty)
            {
                AlsaControl.Restore();
            }
            lock (_diagLock)
            {
                _t3AfterRestore = AlsaControl.GetDebugSummary();
            }
            DebugLog.RecordEvent("session", "dispose", new { firstFrameLatencyMs = _firstFrameLatencyMs, syncCount = _syncCount, resyncCount = _resyncCount }, _sessionId);
            var summary = BuildDebugSummary("dispose", preDec, preRes, preOut);
            _lastDebugSummary = summary;
            DebugLog.PersistLastSessionSummary(summary);
            DebugLog.Flush();
        }
    }
}
