using System;
using System.Runtime.InteropServices;

namespace VetroAudioBridge
{
    internal sealed unsafe class Resampler : IDisposable
    {
        public const int OutSampleRate = 48000;
        private const long LayoutStereo = 0x3;
        private const long Layout51Side = 0x60F;
        private const long Layout71 = 0x63F;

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
        private byte[] _s24Buf = new byte[65536 * 8 * 3];
        private int _lastCompDelta;
        private int _lastCompRc;
        private bool _forceResampleFlag;

        public int FinalOutChannels => _finalOutChannels;
        public int CurrentCompensationDelta => _lastCompDelta;
        public int LastCompensationRc => _lastCompRc;

        public void Configure(int inRate, int inFmt, long inLayout, int inChannels, bool stereoDownmix, int? forcedOutChannels = null)
        {
            ConfigureInternal(inRate, inFmt, inLayout, inChannels, stereoDownmix, forcedOutChannels, forceResample: _forceResampleFlag);
        }

        private void ConfigureInternal(int inRate, int inFmt, long inLayout, int inChannels, bool stereoDownmix, int? forcedOutChannels, bool forceResample)
        {
            long normalizedInLayout = inLayout != 0 ? inLayout : NativeInterop.DefaultLayoutForChannels(inChannels);
            int targetFinalCh = forcedOutChannels ?? (inChannels > 6 && !stereoDownmix ? 8 : 6);
            int targetSwrCh = stereoDownmix ? 2 : targetFinalCh;

            if (_swr != IntPtr.Zero &&
                _inRate == inRate &&
                _inFmt == inFmt &&
                _inLayout == normalizedInLayout &&
                _inChannels == inChannels &&
                _stereoDownmix == stereoDownmix &&
                _finalOutChannels == targetFinalCh &&
                _forceResampleFlag == forceResample)
            {
                return;
            }

            ResetSwr();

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
            _lastCompDelta = 0;
            _lastCompRc = 0;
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
                ConfigureInternal(savedRate, savedFmt, savedLayout, savedCh, savedDownmix, savedFinalCh, forceResample: true);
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

        public (byte[] buffer, int byteCount, int sampleCount) ConvertAndPack(IntPtr* inPtrs, int inSamples, double gainDb)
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
            if (conv <= 0) return (_s24Buf, 0, 0);

            int bytes = PackS32ToS24Le(conv, gainDb);
            return (_s24Buf, bytes, conv);
        }

        public (byte[] buffer, int byteCount, int sampleCount) FlushAndPack(double gainDb)
        {
            if (_swr == IntPtr.Zero) return (_s24Buf, 0, 0);
            int outCap = 16384;
            EnsureOutMem(outCap, _swrOutChannels);
            IntPtr* outPtrs = stackalloc IntPtr[1];
            outPtrs[0] = _swrOutMem;
            int conv = NativeInterop.swr_convert!(_swr, (IntPtr)outPtrs, outCap, IntPtr.Zero, 0);
            if (conv <= 0) return (_s24Buf, 0, 0);
            int bytes = PackS32ToS24Le(conv, gainDb);
            return (_s24Buf, bytes, conv);
        }

        private void EnsureOutMem(int samples, int channels)
        {
            if (_swrOutMem != IntPtr.Zero && _swrOutCapSamples >= samples) return;
            if (_swrOutMem != IntPtr.Zero) Marshal.FreeHGlobal(_swrOutMem);
            _swrOutCapSamples = Math.Max(samples, 16384);
            _swrOutMem = Marshal.AllocHGlobal(_swrOutCapSamples * Math.Max(channels, 8) * 4);
        }

        internal static long ComputeLinearGainQ32(double gainLinear) =>
            (long)Math.Round(gainLinear * (8388607.0 / 2147483648.0) * 4294967296.0);

        internal static int ScaleLinearFixedPoint(int raw, long gainQ32) =>
            (int)(((long)raw * gainQ32 + 0x80000000L) >> 32);

        private int PackS32ToS24Le(int samples, double gainDb)
        {
            int bytes = samples * _finalOutChannels * 3;
            if (bytes > _s24Buf.Length) _s24Buf = new byte[bytes];

            int* src = (int*)_swrOutMem;
            bool expandStereoToMulti = _swrOutChannels == 2 && _finalOutChannels > 2;
            bool applyGain = gainDb > 0.05;
            double gainLinear = applyGain ? Math.Pow(10.0, Math.Clamp(gainDb, 0.0, 24.0) / 20.0) : 1.0;
            const double knee = 0.8912509381337456; // 10^(-1/20)
            long gainQ32 = applyGain ? ComputeLinearGainQ32(gainLinear) : 0L;
            double kneeRawD = (knee / gainLinear) * 2147483648.0;
            int kneeRaw = kneeRawD >= int.MaxValue ? int.MaxValue : (int)kneeRawD;

            fixed (byte* dstBase = _s24Buf)
            {
                byte* dst = dstBase;
                if (!expandStereoToMulti)
                {
                    int count = samples * _finalOutChannels;
                    if (!applyGain)
                    {
                        for (int i = 0; i < count; i++)
                        {
                            int v = src[i] >> 8;
                            dst[0] = (byte)v;
                            dst[1] = (byte)(v >> 8);
                            dst[2] = (byte)(v >> 16);
                            dst += 3;
                        }
                    }
                    else
                    {
                        int negKnee = -kneeRaw;
                        for (int i = 0; i < count; i++)
                        {
                            int raw = src[i];
                            int v = (raw > negKnee && raw < kneeRaw)
                                ? ScaleLinearFixedPoint(raw, gainQ32)
                                : ApplyGainAndSoftLimiter(raw, gainLinear);
                            dst[0] = (byte)v;
                            dst[1] = (byte)(v >> 8);
                            dst[2] = (byte)(v >> 16);
                            dst += 3;
                        }
                    }
                }
                else
                {
                    int zeroBytesPerFrame = (_finalOutChannels - 2) * 3;
                    int negKnee = -kneeRaw;
                    for (int s = 0; s < samples; s++)
                    {
                        int lRaw = src[s * 2];
                        int rRaw = src[s * 2 + 1];
                        int l;
                        int r;
                        if (!applyGain)
                        {
                            l = lRaw >> 8;
                            r = rRaw >> 8;
                        }
                        else
                        {
                            l = (lRaw > negKnee && lRaw < kneeRaw)
                                ? ScaleLinearFixedPoint(lRaw, gainQ32)
                                : ApplyGainAndSoftLimiter(lRaw, gainLinear);
                            r = (rRaw > negKnee && rRaw < kneeRaw)
                                ? ScaleLinearFixedPoint(rRaw, gainQ32)
                                : ApplyGainAndSoftLimiter(rRaw, gainLinear);
                        }
                        dst[0] = (byte)l;
                        dst[1] = (byte)(l >> 8);
                        dst[2] = (byte)(l >> 16);
                        dst[3] = (byte)r;
                        dst[4] = (byte)(r >> 8);
                        dst[5] = (byte)(r >> 16);
                        dst += 6;
                        for (int z = 0; z < zeroBytesPerFrame; z++) *dst++ = 0;
                    }
                }
            }
            return bytes;
        }

        // Soft limiter above -1.0 dBFS (0.89125) to protect speakers against clipping on boosted mixes
        public static int ApplyGainAndSoftLimiter(int s32Sample, double gainLinear)
        {
            double norm = (s32Sample / 2147483648.0) * gainLinear;
            double abs = Math.Abs(norm);
            const double knee = 0.8912509381337456; // 10^(-1/20)
            if (abs > knee)
            {
                const double headroom = 1.0 - knee;
                double excess = (abs - knee) / headroom;
                double limited = knee + headroom * Math.Tanh(excess);
                norm = norm >= 0 ? limited : -limited;
            }
            long scaled = (long)Math.Round(norm * 8388607.0);
            if (scaled > 8388607) scaled = 8388607;
            else if (scaled < -8388608) scaled = -8388608;
            return (int)scaled;
        }

        private void ResetSwr()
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
        }
    }
}
