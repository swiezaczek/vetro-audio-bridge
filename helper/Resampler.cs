using System;
using System.Runtime.InteropServices;

namespace VetroAudioBridge
{
    internal enum NightModeLevel
    {
        Off = 0,
        Light = 1,
        Strong = 2
    }

    internal enum EarcDspMode
    {
        BitExact = 0,
        KeepDsp = 1,
        Off = 2
    }

    internal readonly struct DspParams
    {
        public readonly double GainDb;
        public readonly double DialogBoostDb;
        public readonly NightModeLevel NightMode;

        public DspParams(double gainDb, double dialogBoostDb, NightModeLevel nightMode)
        {
            GainDb = Math.Clamp(gainDb, 0.0, 24.0);
            DialogBoostDb = Math.Clamp(dialogBoostDb, 0.0, 9.0);
            NightMode = nightMode;
        }

        public bool IsBitExact => GainDb <= 0.05 && DialogBoostDb <= 0.05 && NightMode == NightModeLevel.Off;
    }

    internal sealed unsafe class Resampler : IDisposable
    {
        public const int OutSampleRate = 48000;
        private const long LayoutStereo = 0x3;
        private const long Layout51Side = 0x60F;
        private const long Layout71 = 0x63F;
        private const long MaskFrontCenter = 0x4L;
        private const int DrcBlockFrames = 64;
        private const double BaseCenterMixLevel = 0.7071067811865476; // 1/sqrt(2)
        private const double CeilingDefault = 1.0;
        private const double CeilingNightLight = 0.8912509381337456; // -1.0 dBFS
        private const double CeilingNightStrong = 0.7079457843841379; // -3.0 dBFS

        private IntPtr _swr = IntPtr.Zero;
        private int _inRate;
        private int _inFmt = -1;
        private long _inLayout;
        private int _inChannels;
        private bool _stereoDownmix;
        private int _swrOutChannels; // 2 for stereoDownmix, 6 or 8 for auto-mch
        private int _finalOutChannels; // always 6 or 8 for DEC1 (or 2 if --out-channels 2)
        private IntPtr _swrOutMem = IntPtr.Zero;
        private int _swrOutCapSamples;
        private IntPtr _stageMem = IntPtr.Zero;
        private int _stageCapSamples;
        private int _stageSamples;
        private double _stageStartPtsMs;
        private double _stageEndPtsMs;
        private bool _hasStagedPts;
        private byte[] _s24Buf = new byte[65536 * 8 * 3];
        private int _lastCompDelta;
        private int _lastCompRc;
        private bool _forceResampleFlag;
        private double _configuredDialogDb;
        private double _drcEnv;
        private double _drcCurGain = 1.0;
        private long _swrZeroCount;
        private long _swrErrorCount;
        private int _lastSwrRc;
        private int _reconfigureCount;
        private readonly long _limiterHitsBase = System.Threading.Volatile.Read(ref _globalLimiterHits);
        private static long _globalLimiterHits;

        public int FinalOutChannels => _finalOutChannels;
        public int CurrentCompensationDelta => _lastCompDelta;
        public int LastCompensationRc => _lastCompRc;
        public int StagedSamples => _stageSamples;

        public object GetDebugInfo() => new
        {
            inRate = _inRate,
            inFmt = _inFmt,
            inLayoutHex = "0x" + _inLayout.ToString("X"),
            inChannels = _inChannels,
            stereoDownmix = _stereoDownmix,
            swrOutChannels = _swrOutChannels,
            finalOutChannels = _finalOutChannels,
            forceResampleFlag = _forceResampleFlag,
            configuredDialogDb = _configuredDialogDb,
            lastCompDelta = _lastCompDelta,
            lastCompRc = _lastCompRc,
            reconfigureCount = _reconfigureCount,
            swrZeroCount = _swrZeroCount,
            swrErrorCount = _swrErrorCount,
            lastSwrRc = _lastSwrRc,
            limiterHits = Math.Max(0L, System.Threading.Volatile.Read(ref _globalLimiterHits) - _limiterHitsBase)
        };

        public bool NeedsReconfigure(int inRate, int inFmt, long inLayout, int inChannels, bool stereoDownmix, int? forcedOutChannels = null, double dialogBoostDb = 0.0)
        {
            long normalizedInLayout = inLayout != 0 ? inLayout : NativeInterop.DefaultLayoutForChannels(inChannels);
            int targetFinalCh = forcedOutChannels ?? (inChannels > 6 && !stereoDownmix ? 8 : 6);
            bool wantCenterMix = stereoDownmix && (normalizedInLayout & MaskFrontCenter) != 0;
            double targetSwrDialogDb = wantCenterMix ? Math.Clamp(dialogBoostDb, 0.0, 9.0) : 0.0;
            return _swr == IntPtr.Zero ||
                   _inRate != inRate ||
                   _inFmt != inFmt ||
                   _inLayout != normalizedInLayout ||
                   _inChannels != inChannels ||
                   _stereoDownmix != stereoDownmix ||
                   _finalOutChannels != targetFinalCh ||
                   Math.Abs(_configuredDialogDb - targetSwrDialogDb) >= 0.05;
        }

        public bool ShouldFlushStagedForPts(double nextFrameStartMs) =>
            _stageSamples > 0 && _hasStagedPts && Math.Abs(nextFrameStartMs - _stageEndPtsMs) > 25.0;

        public void Configure(int inRate, int inFmt, long inLayout, int inChannels, bool stereoDownmix, int? forcedOutChannels = null, double dialogBoostDb = 0.0)
        {
            long normalizedInLayout = inLayout != 0 ? inLayout : NativeInterop.DefaultLayoutForChannels(inChannels);
            int targetFinalCh = forcedOutChannels ?? (inChannels > 6 && !stereoDownmix ? 8 : 6);
            bool sameFormatOnlyDialogChanged =
                _swr != IntPtr.Zero &&
                _inRate == inRate &&
                _inFmt == inFmt &&
                _inLayout == normalizedInLayout &&
                _inChannels == inChannels &&
                _stereoDownmix == stereoDownmix &&
                _finalOutChannels == targetFinalCh;
            ConfigureInternal(inRate, inFmt, inLayout, inChannels, stereoDownmix, forcedOutChannels, forceResample: _forceResampleFlag, dialogBoostDb: dialogBoostDb, preserveDrc: sameFormatOnlyDialogChanged, preserveStaged: false);
        }

        private void ConfigureInternal(int inRate, int inFmt, long inLayout, int inChannels, bool stereoDownmix, int? forcedOutChannels, bool forceResample, double dialogBoostDb, bool preserveDrc = false, bool preserveStaged = false)
        {
            long normalizedInLayout = inLayout != 0 ? inLayout : NativeInterop.DefaultLayoutForChannels(inChannels);
            int targetFinalCh = forcedOutChannels ?? (inChannels > 6 && !stereoDownmix ? 8 : 6);
            int targetSwrCh = stereoDownmix ? 2 : targetFinalCh;
            bool wantCenterMix = stereoDownmix && (normalizedInLayout & MaskFrontCenter) != 0;
            double targetSwrDialogDb = wantCenterMix ? Math.Clamp(dialogBoostDb, 0.0, 9.0) : 0.0;

            if (_swr != IntPtr.Zero &&
                _inRate == inRate &&
                _inFmt == inFmt &&
                _inLayout == normalizedInLayout &&
                _inChannels == inChannels &&
                _stereoDownmix == stereoDownmix &&
                _finalOutChannels == targetFinalCh &&
                _forceResampleFlag == forceResample &&
                Math.Abs(_configuredDialogDb - targetSwrDialogDb) < 0.05)
            {
                return;
            }

            ResetSwr(preserveDrc: preserveDrc, preserveStaged: preserveStaged);

            long swrOutLayout = targetSwrCh switch
            {
                2 => LayoutStereo,
                8 => Layout71,
                _ => Layout51Side
            };

            _swr = NativeInterop.swr_alloc_set_opts!(
                IntPtr.Zero,
                swrOutLayout,
                NativeInterop.AV_SAMPLE_FMT_S32,
                OutSampleRate,
                normalizedInLayout,
                inFmt,
                inRate,
                0,
                IntPtr.Zero);

            if (_swr == IntPtr.Zero)
            {
                throw new InvalidOperationException("swr_alloc_set_opts failed");
            }

            NativeInterop.av_opt_set!(_swr, "resampler", "swr", 0);
            NativeInterop.av_opt_set!(_swr, "filter_type", "kaiser", 0);
            bool sameRateCompOnly = inRate == OutSampleRate;
            NativeInterop.av_opt_set_int!(_swr, "filter_size", sameRateCompOnly ? 16 : 32, 0);
            NativeInterop.av_opt_set_int!(_swr, "phase_shift", sameRateCompOnly ? 8 : 10, 0);
            NativeInterop.av_opt_set_double!(_swr, "cutoff", 0.95, 0);
            if (forceResample)
            {
                // SWR_FLAG_RESAMPLE = 1: ensures swr_set_compensation works on 48kHz -> 48kHz streams
                NativeInterop.av_opt_set_int!(_swr, "swr_flags", 1, 0);
            }

            // Preserve clean 2.0 stereo into 6ch container without phantom center/surround upmix
            if (!stereoDownmix && inChannels == 2 && targetSwrCh == 6 && NativeInterop.swr_set_matrix != null)
            {
                // stride = inChannels (2), rows = outChannels (6): FL->FL, FR->FR, others 0
                double* matrix = stackalloc double[6 * 2];
                for (int i = 0; i < 12; i++) matrix[i] = 0.0;
                matrix[0 * 2 + 0] = 1.0; // out[0] FL <- in[0] L
                matrix[1 * 2 + 1] = 1.0; // out[1] FR <- in[1] R
                NativeInterop.swr_set_matrix(_swr, (IntPtr)matrix, 2);
            }
            if (wantCenterMix && targetSwrDialogDb > 0.05 && NativeInterop.av_opt_set_double != null)
            {
                double centerMix = BaseCenterMixLevel * Math.Pow(10.0, targetSwrDialogDb / 20.0);
                NativeInterop.av_opt_set_double(_swr, "center_mix_level", centerMix, 0);
            }

            int rc = NativeInterop.swr_init!(_swr);
            if (rc < 0)
            {
                NativeInterop.swr_free!(ref _swr);
                throw new InvalidOperationException($"swr_init failed rc={rc} (inRate={inRate}, inFmt={inFmt}, inLayout=0x{normalizedInLayout:X}, outLayout=0x{swrOutLayout:X})");
            }

            _inRate = inRate;
            _inFmt = inFmt;
            _inLayout = normalizedInLayout;
            _inChannels = inChannels;
            _stereoDownmix = stereoDownmix;
            _swrOutChannels = targetSwrCh;
            _finalOutChannels = targetFinalCh;
            _forceResampleFlag = forceResample;
            _configuredDialogDb = targetSwrDialogDb;
            _lastCompDelta = 0;
            _lastCompRc = 0;
            _reconfigureCount++;
        }

        public bool SetCompensation(int sampleDelta, int compensationDistance)
        {
            if (_swr == IntPtr.Zero || NativeInterop.swr_set_compensation == null) return false;
            // swr_set_compensation is one-shot over compensationDistance output samples;
            // only skip redundant zero-reset calls, always re-arm non-zero compensation.
            if (sampleDelta == 0 && _lastCompDelta == 0) return true;
            int rc = NativeInterop.swr_set_compensation(_swr, sampleDelta, compensationDistance);
            if (rc < 0 && sampleDelta != 0 && !_forceResampleFlag && _inRate > 0)
            {
                // Fallback if libswresample requires SWR_FLAG_RESAMPLE pre-set on 48kHz -> 48kHz streams
                int savedRate = _inRate;
                int savedFmt = _inFmt;
                long savedLayout = _inLayout;
                int savedCh = _inChannels;
                bool savedDownmix = _stereoDownmix;
                int savedFinalCh = _finalOutChannels;
                double savedDialogDb = _configuredDialogDb;
                ConfigureInternal(savedRate, savedFmt, savedLayout, savedCh, savedDownmix, savedFinalCh, forceResample: true, dialogBoostDb: savedDialogDb, preserveDrc: true, preserveStaged: true);
                rc = NativeInterop.swr_set_compensation(_swr, sampleDelta, compensationDistance);
            }
            _lastCompRc = rc;
            if (rc >= 0)
            {
                _lastCompDelta = sampleDelta;
                return true;
            }
            return false;
        }

        public (byte[] buffer, int byteCount, int sampleCount) ConvertAndPack(IntPtr* inPtrs, int inSamples, DspParams dsp)
        {
            if (_swr == IntPtr.Zero || inSamples <= 0)
            {
                return (_s24Buf, 0, 0);
            }

            int compPad = Math.Max(512, Math.Abs(_lastCompDelta) + 512);
            int outCap = (int)Math.Ceiling((double)inSamples * OutSampleRate / Math.Max(1, _inRate)) + compPad;
            EnsureOutMem(outCap, _swrOutChannels);

            IntPtr* outPtrs = stackalloc IntPtr[1];
            outPtrs[0] = _swrOutMem;
            int conv = NativeInterop.swr_convert!(_swr, (IntPtr)outPtrs, outCap, (IntPtr)inPtrs, inSamples);
            if (conv < 0) { _swrErrorCount++; _lastSwrRc = conv; return (_s24Buf, 0, 0); }
            if (conv == 0) { _swrZeroCount++; return (_s24Buf, 0, 0); }

            int bytes = PackS32ToS24Le(conv, dsp);
            return (_s24Buf, bytes, conv);
        }

        public (byte[] buffer, int byteCount, int sampleCount) FlushAndPack(DspParams dsp)
        {
            if (_swr == IntPtr.Zero) return (_s24Buf, 0, 0);
            int outCap = 16384;
            EnsureOutMem(outCap, _swrOutChannels);
            IntPtr* outPtrs = stackalloc IntPtr[1];
            outPtrs[0] = _swrOutMem;
            int conv = NativeInterop.swr_convert!(_swr, (IntPtr)outPtrs, outCap, IntPtr.Zero, 0);
            if (conv <= 0) return (_s24Buf, 0, 0);
            int bytes = PackS32ToS24Le(conv, dsp);
            return (_s24Buf, bytes, conv);
        }

        public int ConvertAndStage(IntPtr* inPtrs, int inSamples, double frameStartMs, double frameDurMs)
        {
            if (_swr == IntPtr.Zero || inSamples <= 0) return 0;

            int compPad = Math.Max(512, Math.Abs(_lastCompDelta) + 512);
            int outCap = (int)Math.Ceiling((double)inSamples * OutSampleRate / Math.Max(1, _inRate)) + compPad;
            EnsureStageMem(_stageSamples + outCap, _swrOutChannels);

            IntPtr* outPtrs = stackalloc IntPtr[1];
            outPtrs[0] = _stageMem + (_stageSamples * _swrOutChannels * 4);
            int conv = NativeInterop.swr_convert!(_swr, (IntPtr)outPtrs, outCap, (IntPtr)inPtrs, inSamples);
            if (conv < 0) { _swrErrorCount++; _lastSwrRc = conv; return 0; }
            if (conv == 0) { _swrZeroCount++; return 0; }

            if (_stageSamples == 0 || !_hasStagedPts)
            {
                _stageStartPtsMs = frameStartMs;
                _hasStagedPts = true;
            }
            _stageSamples += conv;
            _stageEndPtsMs = frameStartMs + frameDurMs;
            return conv;
        }

        public (byte[] buffer, int byteCount, int sampleCount, double ptsMs, double endPtsMs) PackStaged(int maxSamplesToEmit, DspParams dsp)
        {
            if (_stageSamples <= 0 || _stageMem == IntPtr.Zero)
            {
                return (_s24Buf, 0, 0, 0.0, 0.0);
            }
            int emit = (maxSamplesToEmit > 0 && maxSamplesToEmit < _stageSamples) ? maxSamplesToEmit : _stageSamples;
            int bytes = emit * _finalOutChannels * 3;
            if (bytes > _s24Buf.Length) _s24Buf = new byte[bytes];
            PackS32Core((int*)_stageMem, _s24Buf, emit, _swrOutChannels, _inLayout, _stereoDownmix, _finalOutChannels, dsp, ref _drcEnv, ref _drcCurGain);

            double emitPts = _stageStartPtsMs;
            double emitEndPts;
            if (emit == _stageSamples)
            {
                emitEndPts = _stageEndPtsMs;
            }
            else
            {
                double spanMs = _stageEndPtsMs - _stageStartPtsMs;
                emitEndPts = spanMs >= 0.0
                    ? (emitPts + (spanMs * emit / _stageSamples))
                    : (emitPts + (emit * 1000.0 / OutSampleRate));
            }

            if (emit < _stageSamples)
            {
                int rem = _stageSamples - emit;
                long copyBytes = (long)rem * _swrOutChannels * 4;
                Buffer.MemoryCopy((byte*)_stageMem + ((long)emit * _swrOutChannels * 4), (byte*)_stageMem, (long)_stageCapSamples * Math.Max(_swrOutChannels, 8) * 4, copyBytes);
                _stageSamples = rem;
                _stageStartPtsMs = emitEndPts;
            }
            else
            {
                _stageSamples = 0;
                _hasStagedPts = false;
            }

            return (_s24Buf, bytes, emit, emitPts, emitEndPts);
        }

        public (byte[] buffer, int byteCount, int sampleCount, double ptsMs, double endPtsMs) FlushStagedAndPack(DspParams dsp) =>
            PackStaged(0, dsp);

        public void ClearStaged()
        {
            _stageSamples = 0;
            _hasStagedPts = false;
        }

        private void EnsureOutMem(int samples, int channels)
        {
            if (_swrOutMem != IntPtr.Zero && _swrOutCapSamples >= samples) return;
            if (_swrOutMem != IntPtr.Zero) Marshal.FreeHGlobal(_swrOutMem);
            _swrOutCapSamples = Math.Max(samples, 16384);
            _swrOutMem = Marshal.AllocHGlobal(_swrOutCapSamples * Math.Max(channels, 8) * 4);
        }

        private void EnsureStageMem(int samples, int channels)
        {
            if (_stageMem != IntPtr.Zero && _stageCapSamples >= samples) return;
            int nextCap = Math.Max(samples, Math.Max(16384, _stageCapSamples * 2));
            int strideBytes = Math.Max(channels, 8) * 4;
            IntPtr nextMem = Marshal.AllocHGlobal(nextCap * strideBytes);
            if (_stageMem != IntPtr.Zero)
            {
                if (_stageSamples > 0)
                {
                    long copyBytes = (long)_stageSamples * _swrOutChannels * 4;
                    Buffer.MemoryCopy((void*)_stageMem, (void*)nextMem, (long)nextCap * strideBytes, copyBytes);
                }
                Marshal.FreeHGlobal(_stageMem);
            }
            _stageMem = nextMem;
            _stageCapSamples = nextCap;
        }

        internal static long ComputeLinearGainQ32(double gainLinear) =>
            (long)Math.Round(gainLinear * (8388607.0 / 2147483648.0) * 4294967296.0);

        internal static int ScaleLinearFixedPoint(int raw, long gainQ32) =>
            (int)(((long)raw * gainQ32 + 0x80000000L) >> 32);

        public static double ComputeDrcGain(double envPeakNorm, NightModeLevel mode)
        {
            if (mode == NightModeLevel.Off) return 1.0;
            double envDb = 20.0 * Math.Log10(Math.Max(envPeakNorm, 1e-9));
            // Noise-floor gate: do not boost digital silence or < -50 dBFS room noise
            double gateT = Math.Clamp((envDb + 50.0) / 14.0, 0.0, 1.0);
            if (gateT <= 0.0) return 1.0;

            double thresholdDb;
            double ratio;
            double maxMakeupDb;
            if (mode == NightModeLevel.Strong)
            {
                thresholdDb = -30.0;
                ratio = 5.0;
                maxMakeupDb = 7.5;
            }
            else
            {
                thresholdDb = -24.0;
                ratio = 2.5;
                maxMakeupDb = 4.0;
            }

            double deltaDb;
            if (envDb >= thresholdDb)
            {
                double over = envDb - thresholdDb;
                deltaDb = -over * (1.0 - (1.0 / ratio));
            }
            else
            {
                double quietSpan = mode == NightModeLevel.Strong ? 6.0 : 12.0;
                double quietFactor = Math.Clamp((thresholdDb - envDb) / quietSpan, 0.0, 1.0);
                deltaDb = gateT * maxMakeupDb * quietFactor;
            }
            return Math.Pow(10.0, deltaDb / 20.0);
        }

        private static double CeilingForMode(NightModeLevel mode) => mode switch
        {
            NightModeLevel.Strong => CeilingNightStrong,
            NightModeLevel.Light => CeilingNightLight,
            _ => CeilingDefault
        };

        private static void WriteS24Sample(byte* dst, int v)
        {
            dst[0] = (byte)v;
            dst[1] = (byte)(v >> 8);
            dst[2] = (byte)(v >> 16);
        }

        internal static byte[] ProcessS32BufferForTest(int[] interleavedS32, int frames, int inChannels, long inLayout, bool stereoDownmix, int finalOutChannels, DspParams dsp, ref double drcEnv, ref double drcCurGain)
        {
            int outBytes = frames * finalOutChannels * 3;
            byte[] outBuf = new byte[outBytes];
            fixed (int* src = interleavedS32)
            {
                PackS32Core(src, outBuf, frames, inChannels, inLayout, stereoDownmix, finalOutChannels, dsp, ref drcEnv, ref drcCurGain);
            }
            return outBuf;
        }

        private int PackS32ToS24Le(int samples, DspParams dsp)
        {
            int bytes = samples * _finalOutChannels * 3;
            if (bytes > _s24Buf.Length) _s24Buf = new byte[bytes];
            PackS32Core((int*)_swrOutMem, _s24Buf, samples, _swrOutChannels, _inLayout, _stereoDownmix, _finalOutChannels, dsp, ref _drcEnv, ref _drcCurGain);
            return bytes;
        }

        private static void PackS32Core(int* src, byte[] dstBuf, int samples, int swrOutChannels, long inLayout, bool stereoDownmix, int finalOutChannels, DspParams dsp, ref double drcEnv, ref double drcCurGain)
        {
            bool expandStereoToMulti = swrOutChannels == 2 && finalOutChannels > 2;
            bool needRampOut = dsp.NightMode == NightModeLevel.Off && Math.Abs(drcCurGain - 1.0) > 1e-4;
            bool hasDiscreteCenter = !stereoDownmix && finalOutChannels >= 6 && (inLayout & MaskFrontCenter) != 0;
            double discreteCenterBoostDb = hasDiscreteCenter ? dsp.DialogBoostDb : 0.0;
            bool useDrcPath = dsp.NightMode != NightModeLevel.Off || needRampOut;

            fixed (byte* dstBase = dstBuf)
            {
                byte* dst = dstBase;

                if (dsp.IsBitExact && !needRampOut)
                {
                    drcEnv = 0.0;
                    drcCurGain = 1.0;
                    if (!expandStereoToMulti)
                    {
                        int count = samples * finalOutChannels;
                        for (int i = 0; i < count; i++)
                        {
                            WriteS24Sample(dst, src[i] >> 8);
                            dst += 3;
                        }
                    }
                    else
                    {
                        int zeroBytesPerFrame = (finalOutChannels - 2) * 3;
                        for (int s = 0; s < samples; s++)
                        {
                            WriteS24Sample(dst, src[s * 2] >> 8);
                            WriteS24Sample(dst + 3, src[s * 2 + 1] >> 8);
                            dst += 6;
                            for (int z = 0; z < zeroBytesPerFrame; z++) *dst++ = 0;
                        }
                    }
                    return;
                }

                double baseGainLinear = dsp.GainDb > 0.05 ? Math.Pow(10.0, dsp.GainDb / 20.0) : 1.0;
                double centerMulLinear = discreteCenterBoostDb > 0.05 ? Math.Pow(10.0, discreteCenterBoostDb / 20.0) : 1.0;
                double ceiling = CeilingForMode(dsp.NightMode);
                double softKnee = ceiling * CeilingNightLight; // knee 1 dB below ceiling

                if (!useDrcPath)
                {
                    drcEnv = 0.0;
                    drcCurGain = 1.0;
                    long baseQ32 = ComputeLinearGainQ32(baseGainLinear);
                    double baseKneeD = (softKnee / baseGainLinear) * 2147483648.0;
                    int baseKneeRaw = baseKneeD >= int.MaxValue ? int.MaxValue : (int)baseKneeD;

                    if (!expandStereoToMulti)
                    {
                        if (discreteCenterBoostDb <= 0.05)
                        {
                            int count = samples * finalOutChannels;
                            int negKnee = -baseKneeRaw;
                            for (int i = 0; i < count; i++)
                            {
                                int raw = src[i];
                                int v = (raw > negKnee && raw < baseKneeRaw)
                                    ? ScaleLinearFixedPoint(raw, baseQ32)
                                    : ApplyGainAndSoftLimiter(raw, baseGainLinear, ceiling);
                                WriteS24Sample(dst, v);
                                dst += 3;
                            }
                        }
                        else
                        {
                            double centerLinear = baseGainLinear * centerMulLinear;
                            long centerQ32 = ComputeLinearGainQ32(centerLinear);
                            double centerKneeD = (softKnee / centerLinear) * 2147483648.0;
                            int centerKneeRaw = centerKneeD >= int.MaxValue ? int.MaxValue : (int)centerKneeD;
                            int negBase = -baseKneeRaw;
                            int negCenter = -centerKneeRaw;

                            for (int f = 0; f < samples; f++)
                            {
                                int* framePtr = src + (f * finalOutChannels);
                                for (int ch = 0; ch < finalOutChannels; ch++)
                                {
                                    int raw = framePtr[ch];
                                    int v;
                                    if (ch == 2)
                                    {
                                        v = (raw > negCenter && raw < centerKneeRaw)
                                            ? ScaleLinearFixedPoint(raw, centerQ32)
                                            : ApplyGainAndSoftLimiter(raw, centerLinear, ceiling);
                                    }
                                    else if (dsp.GainDb <= 0.05)
                                    {
                                        v = raw >> 8;
                                    }
                                    else
                                    {
                                        v = (raw > negBase && raw < baseKneeRaw)
                                            ? ScaleLinearFixedPoint(raw, baseQ32)
                                            : ApplyGainAndSoftLimiter(raw, baseGainLinear, ceiling);
                                    }
                                    WriteS24Sample(dst, v);
                                    dst += 3;
                                }
                            }
                        }
                    }
                    else
                    {
                        int zeroBytesPerFrame = (finalOutChannels - 2) * 3;
                        int negKnee = -baseKneeRaw;
                        for (int s = 0; s < samples; s++)
                        {
                            int lRaw = src[s * 2];
                            int rRaw = src[s * 2 + 1];
                            int l = (lRaw > negKnee && lRaw < baseKneeRaw)
                                ? ScaleLinearFixedPoint(lRaw, baseQ32)
                                : ApplyGainAndSoftLimiter(lRaw, baseGainLinear, ceiling);
                            int r = (rRaw > negKnee && rRaw < baseKneeRaw)
                                ? ScaleLinearFixedPoint(rRaw, baseQ32)
                                : ApplyGainAndSoftLimiter(rRaw, baseGainLinear, ceiling);
                            WriteS24Sample(dst, l);
                            WriteS24Sample(dst + 3, r);
                            dst += 6;
                            for (int z = 0; z < zeroBytesPerFrame; z++) *dst++ = 0;
                        }
                    }
                    return;
                }

                // Linked-channel 64-frame block DRC + per-sample ramp with Q32 fixed-point fast path
                const double Q32Scale = (8388607.0 / 2147483648.0) * 4294967296.0;
                int activeInCh = expandStereoToMulti ? 2 : finalOutChannels;
                int zeroPadBytes = expandStereoToMulti ? (finalOutChannels - 2) * 3 : 0;
                double alphaRelease = dsp.NightMode == NightModeLevel.Strong ? 0.0045 : 0.008;
                double cClamped = Math.Clamp(ceiling, 0.25, 1.0);
                double kneeClamped = cClamped * CeilingNightLight;
                double headroom = cClamped - kneeClamped;
                double invHeadroom = headroom > 1e-9 ? (1.0 / headroom) : 0.0;
                bool boostCenter = hasDiscreteCenter && discreteCenterBoostDb > 0.05;

                for (int bStart = 0; bStart < samples; bStart += DrcBlockFrames)
                {
                    int bCount = Math.Min(DrcBlockFrames, samples - bStart);
                    int blockSamplesTotal = bCount * activeInCh;
                    int* blockPtr = src + (bStart * activeInCh);
                    int maxAbs = 0;
                    for (int i = 0; i < blockSamplesTotal; i++)
                    {
                        int s = blockPtr[i];
                        int abs = s < 0 ? (s == int.MinValue ? int.MaxValue : -s) : s;
                        if (abs > maxAbs) maxAbs = abs;
                    }
                    double blockPeak = maxAbs / 2147483648.0;
                    double alpha = blockPeak > drcEnv ? 0.35 : alphaRelease;
                    drcEnv += alpha * (blockPeak - drcEnv);

                    double targetGain;
                    if (dsp.NightMode == NightModeLevel.Off)
                    {
                        targetGain = drcCurGain + 0.15 * (1.0 - drcCurGain);
                        if (Math.Abs(targetGain - 1.0) <= 1e-4) targetGain = 1.0;
                    }
                    else
                    {
                        targetGain = ComputeDrcGain(drcEnv, dsp.NightMode);
                    }

                    double prevGain = drcCurGain;
                    double gainStep = (targetGain - prevGain) / bCount;
                    double maxDrcGain = targetGain > prevGain ? targetGain : prevGain;
                    double maxBlockGain = baseGainLinear * maxDrcGain * (boostCenter ? centerMulLinear : 1.0);
                    bool blockBelowKnee = (blockPeak * maxBlockGain) <= kneeClamped && maxAbs < int.MaxValue;

                    if (blockBelowKnee)
                    {
                        // Fast path (~95% of blocks): guaranteed no sample reaches soft-limiter knee -> pure integer Q32 scaling
                        bool steadyGain = Math.Abs(targetGain - prevGain) < 1e-6;
                        if (steadyGain)
                        {
                            long baseQ32 = ComputeLinearGainQ32(baseGainLinear * targetGain);
                            if (!expandStereoToMulti)
                            {
                                if (!boostCenter)
                                {
                                    for (int i = 0; i < blockSamplesTotal; i++)
                                    {
                                        WriteS24Sample(dst, ScaleLinearFixedPoint(blockPtr[i], baseQ32));
                                        dst += 3;
                                    }
                                }
                                else
                                {
                                    long centerQ32 = ComputeLinearGainQ32(baseGainLinear * targetGain * centerMulLinear);
                                    for (int f = 0; f < bCount; f++)
                                    {
                                        int* framePtr = blockPtr + (f * finalOutChannels);
                                        for (int ch = 0; ch < finalOutChannels; ch++)
                                        {
                                            WriteS24Sample(dst, ScaleLinearFixedPoint(framePtr[ch], ch == 2 ? centerQ32 : baseQ32));
                                            dst += 3;
                                        }
                                    }
                                }
                            }
                            else
                            {
                                for (int f = 0; f < bCount; f++)
                                {
                                    int* framePtr = blockPtr + (f * 2);
                                    WriteS24Sample(dst, ScaleLinearFixedPoint(framePtr[0], baseQ32));
                                    WriteS24Sample(dst + 3, ScaleLinearFixedPoint(framePtr[1], baseQ32));
                                    dst += 6;
                                    for (int z = 0; z < zeroPadBytes; z++) *dst++ = 0;
                                }
                            }
                        }
                        else
                        {
                            double q32BaseCur = baseGainLinear * (prevGain + 0.5 * gainStep) * Q32Scale;
                            double q32BaseStep = baseGainLinear * gainStep * Q32Scale;
                            double q32CenterCur = boostCenter ? (q32BaseCur * centerMulLinear) : 0.0;
                            double q32CenterStep = boostCenter ? (q32BaseStep * centerMulLinear) : 0.0;

                            for (int f = 0; f < bCount; f++)
                            {
                                long baseQ32 = (long)(q32BaseCur + 0.5);
                                int* framePtr = blockPtr + (f * activeInCh);
                                if (!expandStereoToMulti)
                                {
                                    if (!boostCenter)
                                    {
                                        for (int ch = 0; ch < finalOutChannels; ch++)
                                        {
                                            WriteS24Sample(dst, ScaleLinearFixedPoint(framePtr[ch], baseQ32));
                                            dst += 3;
                                        }
                                    }
                                    else
                                    {
                                        long centerQ32 = (long)(q32CenterCur + 0.5);
                                        for (int ch = 0; ch < finalOutChannels; ch++)
                                        {
                                            WriteS24Sample(dst, ScaleLinearFixedPoint(framePtr[ch], ch == 2 ? centerQ32 : baseQ32));
                                            dst += 3;
                                        }
                                        q32CenterCur += q32CenterStep;
                                    }
                                }
                                else
                                {
                                    WriteS24Sample(dst, ScaleLinearFixedPoint(framePtr[0], baseQ32));
                                    WriteS24Sample(dst + 3, ScaleLinearFixedPoint(framePtr[1], baseQ32));
                                    dst += 6;
                                    for (int z = 0; z < zeroPadBytes; z++) *dst++ = 0;
                                }
                                q32BaseCur += q32BaseStep;
                            }
                        }
                    }
                    else
                    {
                        // Peak block: still use Q32 fixed-point for every sample below knee, and precomputed soft-limiter only on peaks
                        for (int f = 0; f < bCount; f++)
                        {
                            double drcBlockGain = prevGain + gainStep * (f + 0.5);
                            double frameBaseGain = baseGainLinear * drcBlockGain;
                            long baseQ32 = ComputeLinearGainQ32(frameBaseGain);
                            double baseKneeD = (kneeClamped / frameBaseGain) * 2147483648.0;
                            int baseKneeRaw = baseKneeD >= int.MaxValue ? int.MaxValue : (int)baseKneeD;
                            int negBaseKnee = -baseKneeRaw;
                            int* framePtr = blockPtr + (f * activeInCh);

                            if (!expandStereoToMulti)
                            {
                                if (!boostCenter)
                                {
                                    for (int ch = 0; ch < finalOutChannels; ch++)
                                    {
                                        int raw = framePtr[ch];
                                        int v = (raw > negBaseKnee && raw < baseKneeRaw)
                                            ? ScaleLinearFixedPoint(raw, baseQ32)
                                            : ApplySoftLimiterPrecomputed(raw, frameBaseGain, cClamped, kneeClamped, headroom, invHeadroom);
                                        WriteS24Sample(dst, v);
                                        dst += 3;
                                    }
                                }
                                else
                                {
                                    double frameCenterGain = frameBaseGain * centerMulLinear;
                                    long centerQ32 = ComputeLinearGainQ32(frameCenterGain);
                                    double centerKneeD = (kneeClamped / frameCenterGain) * 2147483648.0;
                                    int centerKneeRaw = centerKneeD >= int.MaxValue ? int.MaxValue : (int)centerKneeD;
                                    int negCenterKnee = -centerKneeRaw;

                                    for (int ch = 0; ch < finalOutChannels; ch++)
                                    {
                                        int raw = framePtr[ch];
                                        int v;
                                        if (ch == 2)
                                        {
                                            v = (raw > negCenterKnee && raw < centerKneeRaw)
                                                ? ScaleLinearFixedPoint(raw, centerQ32)
                                                : ApplySoftLimiterPrecomputed(raw, frameCenterGain, cClamped, kneeClamped, headroom, invHeadroom);
                                        }
                                        else
                                        {
                                            v = (raw > negBaseKnee && raw < baseKneeRaw)
                                                ? ScaleLinearFixedPoint(raw, baseQ32)
                                                : ApplySoftLimiterPrecomputed(raw, frameBaseGain, cClamped, kneeClamped, headroom, invHeadroom);
                                        }
                                        WriteS24Sample(dst, v);
                                        dst += 3;
                                    }
                                }
                            }
                            else
                            {
                                int lRaw = framePtr[0];
                                int rRaw = framePtr[1];
                                int l = (lRaw > negBaseKnee && lRaw < baseKneeRaw)
                                    ? ScaleLinearFixedPoint(lRaw, baseQ32)
                                    : ApplySoftLimiterPrecomputed(lRaw, frameBaseGain, cClamped, kneeClamped, headroom, invHeadroom);
                                int r = (rRaw > negBaseKnee && rRaw < baseKneeRaw)
                                    ? ScaleLinearFixedPoint(rRaw, baseQ32)
                                    : ApplySoftLimiterPrecomputed(rRaw, frameBaseGain, cClamped, kneeClamped, headroom, invHeadroom);
                                WriteS24Sample(dst, l);
                                WriteS24Sample(dst + 3, r);
                                dst += 6;
                                for (int z = 0; z < zeroPadBytes; z++) *dst++ = 0;
                            }
                        }
                    }
                    drcCurGain = targetGain;
                }
            }
        }

        private static int ApplySoftLimiterPrecomputed(int s32Sample, double gainLinear, double ceiling, double knee, double headroom, double invHeadroom)
        {
            double norm = (s32Sample / 2147483648.0) * gainLinear;
            double abs = Math.Abs(norm);
            if (abs > knee)
            {
                System.Threading.Interlocked.Increment(ref _globalLimiterHits);
                double excess = (abs - knee) * invHeadroom;
                double limited = knee + headroom * Math.Tanh(excess);
                norm = norm >= 0 ? limited : -limited;
            }
            long scaled = (long)Math.Round(norm * 8388607.0);
            if (scaled > 8388607) scaled = 8388607;
            else if (scaled < -8388608) scaled = -8388608;
            return (int)scaled;
        }

        // Soft limiter above (ceiling - 1 dB) to prevent clipping on boosted/DRC peaks while staying <= ceiling
        public static int ApplyGainAndSoftLimiter(int s32Sample, double gainLinear, double ceiling = CeilingDefault)
        {
            double c = Math.Clamp(ceiling, 0.25, 1.0);
            double knee = c * CeilingNightLight; // 1 dB below ceiling
            double headroom = c - knee;
            double invHeadroom = headroom > 1e-9 ? (1.0 / headroom) : 0.0;
            return ApplySoftLimiterPrecomputed(s32Sample, gainLinear, c, knee, headroom, invHeadroom);
        }

        private void ResetSwr(bool preserveDrc = false, bool preserveStaged = false)
        {
            if (_swr != IntPtr.Zero && NativeInterop.swr_free != null)
            {
                NativeInterop.swr_free(ref _swr);
                _swr = IntPtr.Zero;
            }
            _inRate = 0;
            _inFmt = -1;
            _inLayout = 0;
            _inChannels = 0;
            _lastCompDelta = 0;
            _lastCompRc = 0;
            _forceResampleFlag = false;
            _configuredDialogDb = 0.0;
            if (!preserveDrc)
            {
                _drcEnv = 0.0;
                _drcCurGain = 1.0;
            }
            if (!preserveStaged)
            {
                _stageSamples = 0;
                _hasStagedPts = false;
            }
        }

        internal static (double emitPts, double emitEndPts, double nextStageStartMs) ComputeStagedSplitPtsForTest(
            double stageStartMs, double stageEndMs, int stageSamples, int emitSamples)
        {
            if (emitSamples >= stageSamples || stageSamples <= 0)
            {
                return (stageStartMs, stageEndMs, stageEndMs);
            }
            double spanMs = stageEndMs - stageStartMs;
            double emitEndPts = spanMs >= 0.0
                ? (stageStartMs + (spanMs * emitSamples / stageSamples))
                : (stageStartMs + (emitSamples * 1000.0 / OutSampleRate));
            return (stageStartMs, emitEndPts, emitEndPts);
        }

        public void Reset() => ResetSwr();

        public void Dispose()
        {
            ResetSwr();
            if (_swrOutMem != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(_swrOutMem);
                _swrOutMem = IntPtr.Zero;
            }
            if (_stageMem != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(_stageMem);
                _stageMem = IntPtr.Zero;
                _stageCapSamples = 0;
            }
        }
    }
}
