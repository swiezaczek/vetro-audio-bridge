using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace VetroAudioBridge
{
    internal static unsafe class NativeInterop
    {
        public const string LIB_AVUTIL_58 = "/usr/lib/libavutil.so.58";
        public const string LIB_AVFORMAT_60 = "/usr/lib/libavformat.so.60";
        public const string LIB_AVCODEC_60 = "/usr/lib/libavcodec.so.60";
        public const string LIB_SWRESAMPLE_4 = "/usr/lib/libswresample.so.4";
        public const string LIB_AVUTIL_52 = "/usr/local/lib/libavutil.so.52";
        public const string LIB_AVCODEC_55 = "/usr/local/lib/libavcodec.so.55";
        public const string LIB_AUDIOOUT = "/usr/lib/libppi-mm-audioout.so";

        public const int AVMEDIA_TYPE_AUDIO = 1;
        public const int AV_SAMPLE_FMT_U8 = 0;
        public const int AV_SAMPLE_FMT_S16 = 1;
        public const int AV_SAMPLE_FMT_S32 = 2;
        public const int AV_SAMPLE_FMT_FLT = 3;
        public const int AV_SAMPLE_FMT_DBL = 4;
        public const int AV_SAMPLE_FMT_U8P = 5;
        public const int AV_SAMPLE_FMT_S16P = 6;
        public const int AV_SAMPLE_FMT_S32P = 7;
        public const int AV_SAMPLE_FMT_FLTP = 8;
        public const int AV_SAMPLE_FMT_DBLP = 9;
        public const int AV_SAMPLE_FMT_S64 = 10;
        public const int AV_SAMPLE_FMT_S64P = 11;

        public const int AV_CODEC_ID_DTS = 86020;     // 0x15004
        public const int AV_CODEC_ID_FLAC = 86028;    // 0x1500C
        public const int AV_CODEC_ID_MLP = 86045;     // 0x1501D
        public const int AV_CODEC_ID_TRUEHD = 86061;  // 0x1502D
        public const int AV_CODEC_ID_AC3 = 86019;     // 0x15003
        public const int AV_CODEC_ID_EAC3 = 86056;    // 0x15028
        public const int AV_CODEC_ID_AAC = 86018;     // 0x15002
        public const int AV_CODEC_ID_OPUS = 86076;    // 0x1503C
        public const int AV_CODEC_ID_MP3 = 86017;     // 0x15001

        public const int AV_PKT_DATA_SKIP_SAMPLES = 11;
        public const int AVDISCARD_DEFAULT = 0;
        public const int AVDISCARD_ALL = 48;
        public const int AVSEEK_FLAG_BACKWARD = 1;
        public const int AVSEEK_SIZE = 0x10000;
        public const long AV_NOPTS_VALUE = long.MinValue;
        public const int AVERROR_EOF = -541478725; // MKTAG('E','O','F',' ') negated

        // ARM32 (armv7l) struct offsets verified against Samsung Tizen 9 libraries
        public const int OFF_AVFMT_PB = 0x10;
        public const int OFF_AVFMT_NB_STREAMS = 0x18;
        public const int OFF_AVFMT_STREAMS = 0x1C;

        public const int OFF_AVSTREAM_CODECPAR = 0x0C;
        public const int OFF_AVSTREAM_TIMEBASE_NUM = 0x14;
        public const int OFF_AVSTREAM_TIMEBASE_DEN = 0x18;
        public const int OFF_AVSTREAM_DURATION = 0x28;
        public const int OFF_AVSTREAM_DISCARD = 0x3C;
        public const int OFF_AVSTREAM_METADATA = 0x48;

        public const int OFF_AVPAR_CODEC_TYPE = 0x00;
        public const int OFF_AVPAR_CODEC_ID = 0x04;
        public const int OFF_AVPAR_EXTRADATA = 0x0C;
        public const int OFF_AVPAR_EXTRADATA_SIZE = 0x10;
        public const int OFF_AVPAR_FORMAT = 0x14;
        public const int OFF_AVPAR_CHANNEL_LAYOUT_DEPRECATED = 0x60;
        public const int OFF_AVPAR_CHANNELS_DEPRECATED = 0x68;
        public const int OFF_AVPAR_SAMPLE_RATE = 0x6C;
        public const int OFF_AVPAR_BLOCK_ALIGN = 0x70;
        public const int OFF_AVPAR_FRAME_SIZE = 0x74;
        public const int OFF_AVPAR_INITIAL_PADDING = 0x78;
        public const int OFF_AVPAR_CH_LAYOUT_NB_CHANNELS = 0x8C;
        public const int OFF_AVPAR_CH_LAYOUT_MASK = 0x90;

        public const int OFF_AVPKT_PTS = 0x08;
        public const int OFF_AVPKT_DTS = 0x10;
        public const int OFF_AVPKT_DATA = 0x18;
        public const int OFF_AVPKT_SIZE = 0x1C;
        public const int OFF_AVPKT_STREAM_INDEX = 0x20;

        public const int OFF_AVFRAME_EXTENDED_DATA = 0x40;
        public const int OFF_AVFRAME_NB_SAMPLES = 0x4C;
        public const int OFF_AVFRAME_FORMAT = 0x50;
        public const int OFF_AVFRAME_SAMPLE_RATE_60 = 0xA8;
        public const int OFF_AVFRAME_CHANNEL_LAYOUT_60 = 0xB0;
        public const int OFF_AVFRAME_SAMPLE_RATE_55 = 0xE8;
        public const int OFF_AVFRAME_CHANNEL_LAYOUT_55 = 0xF0;

        [StructLayout(LayoutKind.Sequential)]
        public struct AudioOutDev
        {
            public uint Card;
            public uint Device;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct AvDictEntry
        {
            public IntPtr Key;
            public IntPtr Value;
        }

        // Custom AVIO callbacks
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int AvioReadPacketDel(IntPtr opaque, IntPtr buf, int bufSize);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate long AvioSeekDel(IntPtr opaque, long offset, int whence);

        // avformat.so.60
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate IntPtr AvformatAllocContextDel();

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int AvformatOpenInputDel(ref IntPtr ps, [MarshalAs(UnmanagedType.LPStr)] string url, IntPtr fmt, IntPtr opts);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int AvformatFindStreamInfoDel(IntPtr ic, IntPtr opts);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void AvformatCloseInputDel(ref IntPtr ps);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int AvReadFrameDel(IntPtr s, IntPtr pkt);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int AvSeekFrameDel(IntPtr s, int streamIndex, long timestamp, int flags);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int AvformatSeekFileDel(IntPtr s, int streamIndex, long minTs, long ts, long maxTs, int flags);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate IntPtr AvioAllocContextDel(IntPtr buffer, int bufferSize, int writeFlag, IntPtr opaque, IntPtr readPacket, IntPtr writePacket, IntPtr seek);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void AvioContextFreeDel(ref IntPtr s);

        // avutil.so.58 & avutil.so.52
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate IntPtr AvMallocDel(UIntPtr size);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void AvFreeDel(IntPtr ptr);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void AvFreepDel(ref IntPtr ptr);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate IntPtr AvDictGetDel(IntPtr m, [MarshalAs(UnmanagedType.LPStr)] string key, IntPtr prev, int flags);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate IntPtr AvFrameAllocDel();

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void AvFrameFreeDel(ref IntPtr f);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void AvFrameUnrefDel(IntPtr f);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int AvOptSetDel(IntPtr obj, [MarshalAs(UnmanagedType.LPStr)] string name, [MarshalAs(UnmanagedType.LPStr)] string val, int searchFlags);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int AvOptSetIntDel(IntPtr obj, [MarshalAs(UnmanagedType.LPStr)] string name, long val, int searchFlags);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int AvOptSetDoubleDel(IntPtr obj, [MarshalAs(UnmanagedType.LPStr)] string name, double val, int searchFlags);

        // avcodec.so.60 & avcodec.so.55
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate IntPtr AvPacketAllocDel();

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void AvPacketFreeDel(ref IntPtr pkt);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void AvPacketUnrefDel(IntPtr pkt);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate IntPtr AvPacketGetSideDataDel(IntPtr pkt, int type, out int size);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void AvcodecRegisterAllDel();

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate IntPtr AvcodecGetNameDel(int id);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate IntPtr AvcodecFindDecoderDel(int id);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate IntPtr AvcodecFindDecoderByNameDel([MarshalAs(UnmanagedType.LPStr)] string name);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate IntPtr AvcodecAllocContext3Del(IntPtr codec);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int AvcodecParametersToContextDel(IntPtr ctx, IntPtr par);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int AvcodecOpen2Del(IntPtr ctx, IntPtr codec, IntPtr opts);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int AvcodecSendPacketDel(IntPtr ctx, IntPtr pkt);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int AvcodecReceiveFrameDel(IntPtr ctx, IntPtr frame);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void AvcodecFlushBuffersDel(IntPtr ctx);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void AvcodecFreeContextDel(ref IntPtr ctx);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void AvInitPacketDel(IntPtr pkt);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int AvcodecDecodeAudio4Del(IntPtr ctx, IntPtr frame, out int gotFrame, IntPtr pkt);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int AvcodecCloseDel(IntPtr ctx);

        // libswresample.so.4
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate IntPtr SwrAllocSetOptsDel(IntPtr s, long outChLayout, int outSampleFmt, int outSampleRate, long inChLayout, int inSampleFmt, int inSampleRate, int logOffset, IntPtr logCtx);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int SwrInitDel(IntPtr s);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int SwrConvertDel(IntPtr s, IntPtr outBuf, int outCount, IntPtr inBuf, int inCount);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void SwrFreeDel(ref IntPtr s);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int SwrSetCompensationDel(IntPtr s, int sampleDelta, int compensationDistance);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate long SwrGetDelayDel(IntPtr s, long baseFreq);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int SwrSetMatrixDel(IntPtr s, IntPtr matrix, int stride);

        // libppi-mm-audioout.so
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int AudioOutFmtCreateDel(out IntPtr fmt);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int AudioOutFmtDestroyDel(IntPtr fmt);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int AudioOutFmtSetBufferSizeDel(IntPtr fmt, uint fragmentSize, uint fragments);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int AudioOutFmtSetCodecTypeDel(IntPtr fmt, int codecType);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int AudioOutFmtSetChannelsDel(IntPtr fmt, uint channels);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int AudioOutFmtSetSamplerateDel(IntPtr fmt, uint sampleRate);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int AudioOutFmtSetBitDepthDel(IntPtr fmt, uint bitDepth);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int AudioOutFmtSetEndiannessDel(IntPtr fmt, int endianness);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int AudioOutFmtSetSignednessDel(IntPtr fmt, int signedness);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int AudioOutFmtSetGamemodeDel(IntPtr fmt, int gamemode);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int AudioOutFmtSetResourceTypeDel(IntPtr fmt, int resType);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int AudioOutCreateDel(out IntPtr handle);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int AudioOutDestroyDel(IntPtr handle);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int AudioOutOpenDel(ref AudioOutDev dev, IntPtr fmt, IntPtr handle);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int AudioOutStartDel(IntPtr handle);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int AudioOutWriteDel(IntPtr handle, IntPtr buf, uint size, out int written);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int AudioOutFlushDel(IntPtr handle);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int AudioOutCloseDel(IntPtr handle);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int AudioOutGetUintDel(IntPtr handle, out uint val);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int AudioOutGetUlongDel(IntPtr handle, out ulong val);

        private static readonly object _initLock = new object();
        private static bool _initialized;
        private static volatile bool _dec1Verified;

        public static IntPtr HUtil58;
        public static IntPtr HFormat60;
        public static IntPtr HCodec60;
        public static IntPtr HSwr4;
        public static IntPtr HUtil52;
        public static IntPtr HCodec55;
        public static IntPtr HAudioOut;

        // Bound delegates
        public static AvformatAllocContextDel? avformat_alloc_context;
        public static AvformatOpenInputDel? avformat_open_input;
        public static AvformatFindStreamInfoDel? avformat_find_stream_info;
        public static AvformatCloseInputDel? avformat_close_input;
        public static AvReadFrameDel? av_read_frame;
        public static AvSeekFrameDel? av_seek_frame;
        public static AvformatSeekFileDel? avformat_seek_file;
        public static AvioAllocContextDel? avio_alloc_context;
        public static AvioContextFreeDel? avio_context_free;

        public static AvMallocDel? av_malloc_58;
        public static AvFreeDel? av_free_58;
        public static AvFreepDel? av_freep_58;
        public static AvDictGetDel? av_dict_get;
        public static AvFrameAllocDel? av_frame_alloc_58;
        public static AvFrameFreeDel? av_frame_free_58;
        public static AvFrameUnrefDel? av_frame_unref_58;
        public static AvOptSetDel? av_opt_set;
        public static AvOptSetIntDel? av_opt_set_int;
        public static AvOptSetDoubleDel? av_opt_set_double;

        public static AvPacketAllocDel? av_packet_alloc;
        public static AvPacketFreeDel? av_packet_free;
        public static AvPacketUnrefDel? av_packet_unref;
        public static AvPacketGetSideDataDel? av_packet_get_side_data;
        public static AvcodecGetNameDel? avcodec_get_name_60;
        public static AvcodecFindDecoderDel? avcodec_find_decoder_60;
        public static AvcodecFindDecoderByNameDel? avcodec_find_decoder_by_name_60;
        public static AvcodecAllocContext3Del? avcodec_alloc_context3_60;
        public static AvcodecParametersToContextDel? avcodec_parameters_to_context_60;
        public static AvcodecOpen2Del? avcodec_open2_60;
        public static AvcodecSendPacketDel? avcodec_send_packet_60;
        public static AvcodecReceiveFrameDel? avcodec_receive_frame_60;
        public static AvcodecFlushBuffersDel? avcodec_flush_buffers_60;
        public static AvcodecFreeContextDel? avcodec_free_context_60;

        public static AvcodecRegisterAllDel? avcodec_register_all_55;
        public static AvcodecFindDecoderDel? avcodec_find_decoder_55;
        public static AvcodecFindDecoderByNameDel? avcodec_find_decoder_by_name_55;
        public static AvcodecAllocContext3Del? avcodec_alloc_context3_55;
        public static AvcodecOpen2Del? avcodec_open2_55;
        public static AvInitPacketDel? av_init_packet_55;
        public static AvcodecDecodeAudio4Del? avcodec_decode_audio4_55;
        public static AvcodecFlushBuffersDel? avcodec_flush_buffers_55;
        public static AvcodecCloseDel? avcodec_close_55;
        public static AvFreeDel? av_free_52;
        public static AvFrameAllocDel? av_frame_alloc_52;
        public static AvFrameFreeDel? av_frame_free_52;
        public static AvFrameUnrefDel? av_frame_unref_52;

        public static SwrAllocSetOptsDel? swr_alloc_set_opts;
        public static SwrInitDel? swr_init;
        public static SwrConvertDel? swr_convert;
        public static SwrFreeDel? swr_free;
        public static SwrSetCompensationDel? swr_set_compensation;
        public static SwrGetDelayDel? swr_get_delay;
        public static SwrSetMatrixDel? swr_set_matrix;

        public static AudioOutFmtCreateDel? ppi_mm_audioout_format_create;
        public static AudioOutFmtDestroyDel? ppi_mm_audioout_format_destroy;
        public static AudioOutFmtSetBufferSizeDel? ppi_mm_audioout_format_set_buffer_size;
        public static AudioOutFmtSetCodecTypeDel? ppi_mm_audioout_format_set_codec_type;
        public static AudioOutFmtSetChannelsDel? ppi_mm_audioout_format_set_channels;
        public static AudioOutFmtSetSamplerateDel? ppi_mm_audioout_format_set_samplerate;
        public static AudioOutFmtSetBitDepthDel? ppi_mm_audioout_format_set_bit_depth;
        public static AudioOutFmtSetEndiannessDel? ppi_mm_audioout_format_set_endianness;
        public static AudioOutFmtSetSignednessDel? ppi_mm_audioout_format_set_signedness;
        public static AudioOutFmtSetGamemodeDel? ppi_mm_audioout_format_set_gamemode;
        public static AudioOutFmtSetResourceTypeDel? ppi_mm_audioout_format_set_associated_resource_type;
        public static AudioOutCreateDel? ppi_mm_audioout_create;
        public static AudioOutDestroyDel? ppi_mm_audioout_destroy;
        public static AudioOutOpenDel? ppi_mm_audioout_open;
        public static AudioOutStartDel? ppi_mm_audioout_start;
        public static AudioOutWriteDel? ppi_mm_audioout_write;
        public static AudioOutFlushDel? ppi_mm_audioout_flush;
        public static AudioOutCloseDel? ppi_mm_audioout_close;
        public static AudioOutGetUintDel? ppi_mm_audioout_get_buffered_frame_count;
        public static AudioOutGetUlongDel? ppi_mm_audioout_get_current_pcm_level;
        public static AudioOutGetUlongDel? ppi_mm_audioout_get_underrun_count;
        public static AudioOutGetUlongDel? ppi_mm_audioout_get_max_buffer_size;

        private static T? TryFn<T>(IntPtr lib, string name, List<string> missing) where T : Delegate
        {
            if (lib == IntPtr.Zero || !NativeLibrary.TryGetExport(lib, name, out IntPtr p))
            {
                missing.Add(name);
                return null;
            }
            return Marshal.GetDelegateForFunctionPointer<T>(p);
        }

        public sealed class PlatformReport
        {
            public bool Supported { get; set; }
            public Dictionary<string, bool> Libraries { get; set; } = new Dictionary<string, bool>();
            public List<string> MissingSymbols { get; set; } = new List<string>();
            public bool Dec1MixerPresent { get; set; }
            public string? Error { get; set; }
        }

        public static PlatformReport InitializeAndCheck()
        {
            var report = new PlatformReport();
            lock (_initLock)
            {
                var missing = new List<string>();
                if (!_initialized)
                {
                    NativeLibrary.TryLoad(LIB_AVUTIL_58, out HUtil58);
                    NativeLibrary.TryLoad(LIB_AVFORMAT_60, out HFormat60);
                    NativeLibrary.TryLoad(LIB_AVCODEC_60, out HCodec60);
                    NativeLibrary.TryLoad(LIB_SWRESAMPLE_4, out HSwr4);
                    NativeLibrary.TryLoad(LIB_AVUTIL_52, out HUtil52);
                    NativeLibrary.TryLoad(LIB_AVCODEC_55, out HCodec55);
                    NativeLibrary.TryLoad(LIB_AUDIOOUT, out HAudioOut);

                    avformat_alloc_context = TryFn<AvformatAllocContextDel>(HFormat60, "avformat_alloc_context", missing);
                    avformat_open_input = TryFn<AvformatOpenInputDel>(HFormat60, "avformat_open_input", missing);
                    avformat_find_stream_info = TryFn<AvformatFindStreamInfoDel>(HFormat60, "avformat_find_stream_info", missing);
                    avformat_close_input = TryFn<AvformatCloseInputDel>(HFormat60, "avformat_close_input", missing);
                    av_read_frame = TryFn<AvReadFrameDel>(HFormat60, "av_read_frame", missing);
                    av_seek_frame = TryFn<AvSeekFrameDel>(HFormat60, "av_seek_frame", missing);
                    avformat_seek_file = TryFn<AvformatSeekFileDel>(HFormat60, "avformat_seek_file", missing);
                    avio_alloc_context = TryFn<AvioAllocContextDel>(HFormat60, "avio_alloc_context", missing);
                    avio_context_free = TryFn<AvioContextFreeDel>(HFormat60, "avio_context_free", missing);

                    av_malloc_58 = TryFn<AvMallocDel>(HUtil58, "av_malloc", missing);
                    av_free_58 = TryFn<AvFreeDel>(HUtil58, "av_free", missing);
                    av_freep_58 = TryFn<AvFreepDel>(HUtil58, "av_freep", missing);
                    av_dict_get = TryFn<AvDictGetDel>(HUtil58, "av_dict_get", missing);
                    av_frame_alloc_58 = TryFn<AvFrameAllocDel>(HUtil58, "av_frame_alloc", missing);
                    av_frame_free_58 = TryFn<AvFrameFreeDel>(HUtil58, "av_frame_free", missing);
                    av_frame_unref_58 = TryFn<AvFrameUnrefDel>(HUtil58, "av_frame_unref", missing);
                    av_opt_set = TryFn<AvOptSetDel>(HUtil58, "av_opt_set", missing);
                    av_opt_set_int = TryFn<AvOptSetIntDel>(HUtil58, "av_opt_set_int", missing);
                    av_opt_set_double = TryFn<AvOptSetDoubleDel>(HUtil58, "av_opt_set_double", missing);

                    av_packet_alloc = TryFn<AvPacketAllocDel>(HCodec60, "av_packet_alloc", missing);
                    av_packet_free = TryFn<AvPacketFreeDel>(HCodec60, "av_packet_free", missing);
                    av_packet_unref = TryFn<AvPacketUnrefDel>(HCodec60, "av_packet_unref", missing);
                    av_packet_get_side_data = TryFn<AvPacketGetSideDataDel>(HCodec60, "av_packet_get_side_data", missing);
                    avcodec_get_name_60 = TryFn<AvcodecGetNameDel>(HCodec60, "avcodec_get_name", missing);
                    avcodec_find_decoder_60 = TryFn<AvcodecFindDecoderDel>(HCodec60, "avcodec_find_decoder", missing);
                    avcodec_find_decoder_by_name_60 = TryFn<AvcodecFindDecoderByNameDel>(HCodec60, "avcodec_find_decoder_by_name", missing);
                    avcodec_alloc_context3_60 = TryFn<AvcodecAllocContext3Del>(HCodec60, "avcodec_alloc_context3", missing);
                    avcodec_parameters_to_context_60 = TryFn<AvcodecParametersToContextDel>(HCodec60, "avcodec_parameters_to_context", missing);
                    avcodec_open2_60 = TryFn<AvcodecOpen2Del>(HCodec60, "avcodec_open2", missing);
                    avcodec_send_packet_60 = TryFn<AvcodecSendPacketDel>(HCodec60, "avcodec_send_packet", missing);
                    avcodec_receive_frame_60 = TryFn<AvcodecReceiveFrameDel>(HCodec60, "avcodec_receive_frame", missing);
                    avcodec_flush_buffers_60 = TryFn<AvcodecFlushBuffersDel>(HCodec60, "avcodec_flush_buffers", missing);
                    avcodec_free_context_60 = TryFn<AvcodecFreeContextDel>(HCodec60, "avcodec_free_context", missing);

                    avcodec_register_all_55 = TryFn<AvcodecRegisterAllDel>(HCodec55, "avcodec_register_all", missing);
                    avcodec_find_decoder_55 = TryFn<AvcodecFindDecoderDel>(HCodec55, "avcodec_find_decoder", missing);
                    avcodec_find_decoder_by_name_55 = TryFn<AvcodecFindDecoderByNameDel>(HCodec55, "avcodec_find_decoder_by_name", missing);
                    avcodec_alloc_context3_55 = TryFn<AvcodecAllocContext3Del>(HCodec55, "avcodec_alloc_context3", missing);
                    avcodec_open2_55 = TryFn<AvcodecOpen2Del>(HCodec55, "avcodec_open2", missing);
                    av_init_packet_55 = TryFn<AvInitPacketDel>(HCodec55, "av_init_packet", missing);
                    avcodec_decode_audio4_55 = TryFn<AvcodecDecodeAudio4Del>(HCodec55, "avcodec_decode_audio4", missing);
                    avcodec_flush_buffers_55 = TryFn<AvcodecFlushBuffersDel>(HCodec55, "avcodec_flush_buffers", missing);
                    avcodec_close_55 = TryFn<AvcodecCloseDel>(HCodec55, "avcodec_close", missing);
                    av_free_52 = TryFn<AvFreeDel>(HUtil52, "av_free", missing);
                    av_frame_alloc_52 = TryFn<AvFrameAllocDel>(HUtil52, "av_frame_alloc", missing);
                    av_frame_free_52 = TryFn<AvFrameFreeDel>(HUtil52, "av_frame_free", missing);
                    av_frame_unref_52 = TryFn<AvFrameUnrefDel>(HUtil52, "av_frame_unref", missing);

                    swr_alloc_set_opts = TryFn<SwrAllocSetOptsDel>(HSwr4, "swr_alloc_set_opts", missing);
                    swr_init = TryFn<SwrInitDel>(HSwr4, "swr_init", missing);
                    swr_convert = TryFn<SwrConvertDel>(HSwr4, "swr_convert", missing);
                    swr_free = TryFn<SwrFreeDel>(HSwr4, "swr_free", missing);
                    swr_set_compensation = TryFn<SwrSetCompensationDel>(HSwr4, "swr_set_compensation", missing);
                    swr_get_delay = TryFn<SwrGetDelayDel>(HSwr4, "swr_get_delay", missing);
                    swr_set_matrix = TryFn<SwrSetMatrixDel>(HSwr4, "swr_set_matrix", missing);

                    ppi_mm_audioout_format_create = TryFn<AudioOutFmtCreateDel>(HAudioOut, "ppi_mm_audioout_format_create", missing);
                    ppi_mm_audioout_format_destroy = TryFn<AudioOutFmtDestroyDel>(HAudioOut, "ppi_mm_audioout_format_destroy", missing);
                    ppi_mm_audioout_format_set_buffer_size = TryFn<AudioOutFmtSetBufferSizeDel>(HAudioOut, "ppi_mm_audioout_format_set_buffer_size", missing);
                    ppi_mm_audioout_format_set_codec_type = TryFn<AudioOutFmtSetCodecTypeDel>(HAudioOut, "ppi_mm_audioout_format_set_codec_type", missing);
                    ppi_mm_audioout_format_set_channels = TryFn<AudioOutFmtSetChannelsDel>(HAudioOut, "ppi_mm_audioout_format_set_channels", missing);
                    ppi_mm_audioout_format_set_samplerate = TryFn<AudioOutFmtSetSamplerateDel>(HAudioOut, "ppi_mm_audioout_format_set_samplerate", missing);
                    ppi_mm_audioout_format_set_bit_depth = TryFn<AudioOutFmtSetBitDepthDel>(HAudioOut, "ppi_mm_audioout_format_set_bit_depth", missing);
                    ppi_mm_audioout_format_set_endianness = TryFn<AudioOutFmtSetEndiannessDel>(HAudioOut, "ppi_mm_audioout_format_set_endianness", missing);
                    ppi_mm_audioout_format_set_signedness = TryFn<AudioOutFmtSetSignednessDel>(HAudioOut, "ppi_mm_audioout_format_set_signedness", missing);
                    ppi_mm_audioout_format_set_gamemode = TryFn<AudioOutFmtSetGamemodeDel>(HAudioOut, "ppi_mm_audioout_format_set_gamemode", missing);
                    ppi_mm_audioout_format_set_associated_resource_type = TryFn<AudioOutFmtSetResourceTypeDel>(HAudioOut, "ppi_mm_audioout_format_set_associated_resource_type", missing);
                    ppi_mm_audioout_create = TryFn<AudioOutCreateDel>(HAudioOut, "ppi_mm_audioout_create", missing);
                    ppi_mm_audioout_destroy = TryFn<AudioOutDestroyDel>(HAudioOut, "ppi_mm_audioout_destroy", missing);
                    ppi_mm_audioout_open = TryFn<AudioOutOpenDel>(HAudioOut, "ppi_mm_audioout_open", missing);
                    ppi_mm_audioout_start = TryFn<AudioOutStartDel>(HAudioOut, "ppi_mm_audioout_start", missing);
                    ppi_mm_audioout_write = TryFn<AudioOutWriteDel>(HAudioOut, "ppi_mm_audioout_write", missing);
                    ppi_mm_audioout_flush = TryFn<AudioOutFlushDel>(HAudioOut, "ppi_mm_audioout_flush", missing);
                    ppi_mm_audioout_close = TryFn<AudioOutCloseDel>(HAudioOut, "ppi_mm_audioout_close", missing);
                    ppi_mm_audioout_get_buffered_frame_count = TryFn<AudioOutGetUintDel>(HAudioOut, "ppi_mm_audioout_get_buffered_frame_count", missing);
                    ppi_mm_audioout_get_current_pcm_level = TryFn<AudioOutGetUlongDel>(HAudioOut, "ppi_mm_audioout_get_current_pcm_level", missing);
                    ppi_mm_audioout_get_underrun_count = TryFn<AudioOutGetUlongDel>(HAudioOut, "ppi_mm_audioout_get_underrun_count", missing);
                    ppi_mm_audioout_get_max_buffer_size = TryFn<AudioOutGetUlongDel>(HAudioOut, "ppi_mm_audioout_get_max_buffer_size", missing);

                    if (avcodec_register_all_55 != null)
                    {
                        avcodec_register_all_55();
                    }

                    _initialized = missing.Count == 0;
                    report.MissingSymbols = missing;
                }
            }

            report.Libraries[LIB_AVUTIL_58] = HUtil58 != IntPtr.Zero;
            report.Libraries[LIB_AVFORMAT_60] = HFormat60 != IntPtr.Zero;
            report.Libraries[LIB_AVCODEC_60] = HCodec60 != IntPtr.Zero;
            report.Libraries[LIB_SWRESAMPLE_4] = HSwr4 != IntPtr.Zero;
            report.Libraries[LIB_AVUTIL_52] = HUtil52 != IntPtr.Zero;
            report.Libraries[LIB_AVCODEC_55] = HCodec55 != IntPtr.Zero;
            report.Libraries[LIB_AUDIOOUT] = HAudioOut != IntPtr.Zero;

            bool allLibs = true;
            foreach (var kv in report.Libraries)
            {
                if (!kv.Value) allLibs = false;
            }

            bool dec1Ok = false;
            try
            {
                string mixerOut = AlsaControl.RunAmixerArgs(out int exitCode, "cget", "name=main out source select");
                dec1Ok = exitCode == 0 && mixerOut.Contains("MULTIMEDIA DEC1");
            }
            catch (Exception ex)
            {
                report.Error = ex.Message;
            }

            report.Dec1MixerPresent = dec1Ok;
            report.Supported = allLibs && report.MissingSymbols.Count == 0 && dec1Ok;
            if (report.Supported)
            {
                _dec1Verified = true;
            }
            return report;
        }

        public static void EnsureInitialized()
        {
            if (_initialized && _dec1Verified) return;
            var r = InitializeAndCheck();
            if (!r.Supported)
            {
                string missing = r.MissingSymbols.Count > 0 ? ("missing=" + string.Join(",", r.MissingSymbols)) : "";
                throw new InvalidOperationException("Platform unsupported: " + missing + (r.Dec1MixerPresent ? "" : " DEC1_MIXER_MISSING"));
            }
        }

        public static long DefaultLayoutForChannels(int ch) => ch switch
        {
            1 => 0x4,
            2 => 0x3,
            3 => 0x7,
            4 => 0x33,
            5 => 0x37,
            6 => 0x60F, // 5.1(side)
            7 => 0x70F,
            8 => 0x63F, // 7.1
            _ => (1L << Math.Clamp(ch, 1, 16)) - 1
        };

        public static string? ReadDictValue(IntPtr dict, string key)
        {
            if (dict == IntPtr.Zero || av_dict_get == null) return null;
            IntPtr entry = av_dict_get(dict, key, IntPtr.Zero, 0);
            if (entry == IntPtr.Zero) return null;
            IntPtr valPtr = ((AvDictEntry*)entry)->Value;
            return valPtr == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(valPtr);
        }
    }
}
