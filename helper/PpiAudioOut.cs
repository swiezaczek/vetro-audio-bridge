using System;
using System.Threading;

namespace VetroAudioBridge
{
    internal sealed unsafe class PpiAudioOut : IDisposable
    {
        public const int SampleRate = 48000;
        public const int BitDepth = 24;
        public const int ChunkFrames = 1024;
        public const uint DefaultFragments = 8;
        public const uint PreferredFragments6Ch = 12; // 221,184 B <= 256 KB DEC1 hardware buffer (~256 ms)
        public const uint PreferredFragments8Ch = 10; // 245,760 B <= 256 KB DEC1 hardware buffer (~213 ms)
        private const long MaxPreStartFrames = 7168; // Pre-fill up to ~149 ms before ppi_mm_audioout_start() so DSP initial burst never triggers UnderFlw!!!

        private readonly object _lock = new object();
        private IntPtr _fmt = IntPtr.Zero;
        private IntPtr _handle = IntPtr.Zero;
        private bool _opened;
        private bool _started;
        private int _channels;
        private int _frameBytes;
        private uint _fragmentBytes;
        private uint _fragments = DefaultFragments;
        private long _preStartFrames = 6144;
        private long _writtenFrames;
        private ulong _maxBufferBytes;
        private int _enobufsCount;
        private int _lastOpenRc;
        private int _lastStartRc;
        private int _openCount;
        private int _closeCount;
        private int _lastBufferedRc;
        private uint _lastBufferedBytes;
        private int _lastUnderrunRc;
        private ulong _lastUnderrunCount;

        public int Channels => _channels;
        public int FrameBytes => _frameBytes;
        public int FragmentBytes => (int)_fragmentBytes;
        public uint ConfiguredFragments => _fragments;
        public double BufferCapacityMs => _fragments * ChunkFrames * 1000.0 / SampleRate;
        public ulong MaxBufferBytes => _maxBufferBytes;
        public bool IsOpen => _opened;
        public bool IsStarted => _started;
        public long WrittenFrames => _writtenFrames;
        public int EnobufsCount => _enobufsCount;

        public object GetDebugInfo()
        {
            lock (_lock)
            {
                return new
                {
                    card = 2,
                    device = 7,
                    isOpen = _opened,
                    isStarted = _started,
                    channels = _channels,
                    fragments = _fragments,
                    fragmentBytes = _fragmentBytes,
                    bufferCapacityMs = Math.Round(BufferCapacityMs, 1),
                    maxBufferBytes = _maxBufferBytes,
                    writtenFrames = _writtenFrames,
                    enobufsCount = _enobufsCount,
                    openCount = _openCount,
                    closeCount = _closeCount,
                    lastOpenRc = _lastOpenRc,
                    lastStartRc = _lastStartRc,
                    lastBufferedRc = _lastBufferedRc,
                    lastBufferedBytes = _lastBufferedBytes,
                    lastUnderrunRc = _lastUnderrunRc,
                    lastUnderrunCount = _lastUnderrunCount
                };
            }
        }

        public static int PreStartFramesForChannels(int channels)
        {
            uint fragments = channels > 6 ? PreferredFragments8Ch : PreferredFragments6Ch;
            return (int)Math.Min(MaxPreStartFrames, (long)Math.Max(3, (int)fragments - 2) * ChunkFrames);
        }

        public void Open(int channels)
        {
            if (channels != 6 && channels != 8)
            {
                throw new ArgumentOutOfRangeException(nameof(channels), "DEC1 supports 6 or 8 channels");
            }
            lock (_lock)
            {
                uint preferred = channels > 6 ? PreferredFragments8Ch : PreferredFragments6Ch;
                int openRc = TryOpenLocked(channels, preferred);
                if (openRc != 0 && preferred != DefaultFragments)
                {
                    openRc = TryOpenLocked(channels, DefaultFragments);
                }
                if (openRc != 0)
                {
                    CloseLocked();
                    throw new InvalidOperationException("ppi_mm_audioout_open rc=" + openRc);
                }
            }
        }

        private int TryOpenLocked(int channels, uint fragments)
        {
            CloseLocked();
            _channels = channels;
            _frameBytes = channels * 3;
            _fragmentBytes = (uint)(ChunkFrames * _frameBytes);
            _fragments = fragments;
            _preStartFrames = Math.Min(MaxPreStartFrames, (long)Math.Max(3, (int)fragments - 2) * ChunkFrames);
            _writtenFrames = 0;
            _enobufsCount = 0;
            _lastBufferedRc = 0;
            _lastBufferedBytes = 0;
            _lastUnderrunRc = 0;
            _lastUnderrunCount = 0;

            int rc = NativeInterop.ppi_mm_audioout_format_create!(out _fmt);
            if (rc != 0) throw new InvalidOperationException("ppi_mm_audioout_format_create rc=" + rc);

            NativeInterop.ppi_mm_audioout_format_set_buffer_size!(_fmt, _fragmentBytes, fragments);
            NativeInterop.ppi_mm_audioout_format_set_codec_type!(_fmt, 1); // PCM
            NativeInterop.ppi_mm_audioout_format_set_channels!(_fmt, (uint)channels);
            NativeInterop.ppi_mm_audioout_format_set_samplerate!(_fmt, SampleRate);
            NativeInterop.ppi_mm_audioout_format_set_bit_depth!(_fmt, BitDepth);
            NativeInterop.ppi_mm_audioout_format_set_endianness!(_fmt, 0); // LE
            NativeInterop.ppi_mm_audioout_format_set_signedness!(_fmt, 0); // Signed
            NativeInterop.ppi_mm_audioout_format_set_gamemode!(_fmt, 0);
            NativeInterop.ppi_mm_audioout_format_set_associated_resource_type!(_fmt, 0);

            rc = NativeInterop.ppi_mm_audioout_create!(out _handle);
            if (rc != 0)
            {
                CloseLocked();
                throw new InvalidOperationException("ppi_mm_audioout_create rc=" + rc);
            }

            var dev = new NativeInterop.AudioOutDev { Card = 2, Device = 7 };
            int openRc = NativeInterop.ppi_mm_audioout_open!(ref dev, _fmt, _handle);
            _lastOpenRc = openRc;
            if (openRc != 0)
            {
                CloseLocked();
                return openRc;
            }

            NativeInterop.ppi_mm_audioout_get_max_buffer_size!(_handle, out _maxBufferBytes);
            _openCount++;
            _opened = true;
            _started = false;
            return 0;
        }

        private void StartLocked()
        {
            if (_started || !_opened || _handle == IntPtr.Zero) return;
            int src = NativeInterop.ppi_mm_audioout_start!(_handle);
            _lastStartRc = src;
            if (src != 0) throw new InvalidOperationException("ppi_mm_audioout_start rc=" + src);
            _started = true;
        }

        public void EnsureStarted()
        {
            lock (_lock)
            {
                if (_opened && !_started && _writtenFrames > 0)
                {
                    StartLocked();
                }
            }
        }

        public bool WriteBlocking(byte[] pcm, int offset, int byteCount, Func<bool> shouldAbort)
        {
            int remaining = byteCount - (byteCount % _frameBytes);
            int curOffset = offset;
            int consecutiveBackpressure = 0;

            while (remaining > 0)
            {
                if (shouldAbort()) return false;

                int toWrite = Math.Min((int)_fragmentBytes, remaining);
                toWrite -= (toWrite % _frameBytes);
                if (toWrite <= 0) break;

                int wrc;
                int writtenBytes;
                lock (_lock)
                {
                    if (!_opened || _handle == IntPtr.Zero) return false;
                    fixed (byte* p = &pcm[curOffset])
                    {
                        wrc = NativeInterop.ppi_mm_audioout_write!(_handle, (IntPtr)p, (uint)toWrite, out writtenBytes);
                    }
                    if (wrc == 0 && writtenBytes > 0)
                    {
                        consecutiveBackpressure = 0;
                        _writtenFrames += writtenBytes / _frameBytes;
                        curOffset += writtenBytes;
                        remaining -= writtenBytes;
                        if (!_started && _writtenFrames >= _preStartFrames)
                        {
                            StartLocked();
                        }
                    }
                    else if (wrc == -105 || wrc == -11) // ENOBUFS / EAGAIN
                    {
                        if (!_started && _writtenFrames > 0)
                        {
                            StartLocked();
                        }
                        _enobufsCount++;
                        consecutiveBackpressure++;
                    }
                    else
                    {
                        throw new InvalidOperationException("ppi_mm_audioout_write failed rc=" + wrc + " written=" + writtenBytes);
                    }
                }

                if (wrc == -105 || wrc == -11)
                {
                    if (consecutiveBackpressure > 300) // >3s stalled
                    {
                        throw new TimeoutException("DEC1 write backpressure stalled rc=" + wrc);
                    }
                    Thread.Sleep(10);
                }
            }
            return true;
        }

        public void DrainEof(Func<bool> shouldAbort)
        {
            if (!_opened) return;
            EnsureStarted();
            if (!_started) return;
            // Pad ~0.8s of silence so ~0.76s DSP hardware tail finishes before flush/close
            int totalSilenceFrames = (int)(0.82 * SampleRate);
            int chunkFrames = ChunkFrames;
            byte[] silence = new byte[chunkFrames * _frameBytes];
            int sent = 0;
            while (sent < totalSilenceFrames && !shouldAbort())
            {
                int nFrames = Math.Min(chunkFrames, totalSilenceFrames - sent);
                if (!WriteBlocking(silence, 0, nFrames * _frameBytes, shouldAbort)) break;
                sent += nFrames;
            }
        }

        public (double bufferedMs, uint bufferedFrames, uint bufferedBytes, ulong underruns, ulong pcmLevel) QueryTelemetry()
        {
            lock (_lock)
            {
                if (!_opened || _handle == IntPtr.Zero || _frameBytes <= 0)
                {
                    return (0, 0, 0, 0, 0);
                }
                int bfRc = NativeInterop.ppi_mm_audioout_get_buffered_frame_count!(_handle, out uint bfBytes);
                int urRc = NativeInterop.ppi_mm_audioout_get_underrun_count!(_handle, out ulong ur);
                _lastBufferedRc = bfRc;
                uint effectiveBfBytes = bfRc == 0 ? bfBytes : 0u;
                _lastBufferedBytes = effectiveBfBytes;
                _lastUnderrunRc = urRc;
                if (urRc == 0) _lastUnderrunCount = ur;
                ulong effectiveUr = urRc == 0 ? ur : _lastUnderrunCount;
                double ms = effectiveBfBytes * 1000.0 / ((double)SampleRate * _frameBytes);
                uint frames = effectiveBfBytes / (uint)_frameBytes;
                return (ms, frames, effectiveBfBytes, effectiveUr, 0UL);
            }
        }

        public void CloseAndFlush()
        {
            lock (_lock)
            {
                CloseLocked();
            }
        }

        private void CloseLocked()
        {
            IntPtr h = _handle;
            IntPtr f = _fmt;
            bool wasStarted = _started;
            bool wasOpened = _opened;
            _handle = IntPtr.Zero;
            _fmt = IntPtr.Zero;
            _opened = false;
            _started = false;
            if (wasOpened) _closeCount++;
            if (h != IntPtr.Zero)
            {
                if (wasStarted)
                {
                    try { NativeInterop.ppi_mm_audioout_flush?.Invoke(h); } catch { }
                }
                try { NativeInterop.ppi_mm_audioout_close?.Invoke(h); } catch { }
                try { NativeInterop.ppi_mm_audioout_destroy?.Invoke(h); } catch { }
            }
            if (f != IntPtr.Zero)
            {
                try { NativeInterop.ppi_mm_audioout_format_destroy?.Invoke(f); } catch { }
            }
        }

        public void Dispose() => CloseAndFlush();
    }
}
