using System.Globalization;
using System.Text;

namespace AudioBridge;

public sealed record PatchDef(string Label, string TargetLib, uint FileOffset, byte[] Expected, byte[] Replacement);

public sealed record MuseSymbols(
    uint FnSetArg,
    uint FnStrdup,
    uint FnFree,
    uint FnUsleep,
    uint FnGetStaticPad,
    uint FnAddProbe,
    uint FnObjUnref,
    uint FnGetCurrCaps,
    uint FnCapsGetStruct,
    uint FnStructGetInt,
    uint FnMiniObjUnref,
    uint FnMalloc0);

public sealed class DspConfig
{
    public bool Enabled { get; set; } = true;
    public double TvParityGainDb { get; set; } = 6.0;    // 0.0 .. 9.0 dB (TV Speakers default +6 dB to match HW AC-3 RF)
    public double DialogBoostDb { get; set; } = 0.0;     // 0.0 .. 9.0 dB (discrete FC via channel-aware mix-matrix on 5.1/7.1)
    public bool ExtraDialog { get; set; } = false;       // +3.0 dB extra dialog boost toggle (clamped to 9.0 dB total)
    public bool LimiterEnabled { get; set; } = true;     // rglimiter (0.000% THD below -6.02 dBFS)
    public bool NightMode { get; set; } = false;         // DNSE AutoVolume Night (when TV DSP Guard active) + gentle Night DSP
    public string EarcDspMode { get; set; } = "bit-exact"; // "bit-exact" | "keep-dsp" | "force-dsp"
    public string OutputMode { get; set; } = "auto-mch";   // "auto-mch" | "stereo-downmix"
    public string TvDspGuardMode { get; set; } = "full";   // "full" | "keep-tone" | "off"
    public int FastRenderingMs { get; set; } = 40;       // 0 | 40 | 80 (strictly <= 80 ms per libgstmmpcmsink)
    public bool VodBufferTuning { get; set; } = true;    // 32 MB ring buffer + 3.0 s buffering time via in-RAM code_ini
    public uint HttpMaxRingBufferBytes { get; set; } = 33554432; // 32 MB
    public double HttpBufferingTimeSec { get; set; } = 3.0;      // 3.0 s -> 3000.0 ms

    public void Clamp()
    {
        if (double.IsNaN(TvParityGainDb) || double.IsInfinity(TvParityGainDb)) TvParityGainDb = 6.0;
        TvParityGainDb = Math.Clamp(TvParityGainDb, 0.0, 9.0);

        if (double.IsNaN(DialogBoostDb) || double.IsInfinity(DialogBoostDb)) DialogBoostDb = 0.0;
        DialogBoostDb = Math.Clamp(DialogBoostDb, 0.0, 9.0);

        if (EarcDspMode != "bit-exact" && EarcDspMode != "keep-dsp" && EarcDspMode != "force-dsp")
            EarcDspMode = "bit-exact";

        if (OutputMode != "auto-mch" && OutputMode != "stereo-downmix")
            OutputMode = "auto-mch";

        if (TvDspGuardMode != "full" && TvDspGuardMode != "keep-tone" && TvDspGuardMode != "off")
            TvDspGuardMode = "full";

        // Enforce libgstmmpcmsink <= 80 ms constraint (never 200 ms!)
        if (FastRenderingMs < 0) FastRenderingMs = 0;
        if (FastRenderingMs > 80) FastRenderingMs = 80;

        if (HttpMaxRingBufferBytes < 5242880) HttpMaxRingBufferBytes = 5242880;
        if (HttpMaxRingBufferBytes > 67108864) HttpMaxRingBufferBytes = 67108864;

        if (double.IsNaN(HttpBufferingTimeSec) || double.IsInfinity(HttpBufferingTimeSec)) HttpBufferingTimeSec = 3.0;
        HttpBufferingTimeSec = Math.Clamp(HttpBufferingTimeSec, 1.0, 10.0);
    }

    public double TotalDialogBoostDb() =>
        Math.Clamp(DialogBoostDb + (ExtraDialog ? 3.0 : 0.0), 0.0, 9.0);

    public string Fingerprint() =>
        $"{Enabled}|{TvParityGainDb:F2}|{DialogBoostDb:F2}|{ExtraDialog}|{LimiterEnabled}|{NightMode}|{EarcDspMode}|{OutputMode}|{TvDspGuardMode}|{FastRenderingMs}|{VodBufferTuning}|{HttpMaxRingBufferBytes}|{HttpBufferingTimeSec:F2}";
}

public sealed record EffectiveDspPlan(
    bool EnableDsp,
    double BaseGainDb,
    double DialogBoostDb,
    bool LimiterEnabled,
    string OutputMode,
    string Reason);

public static class Trampoline
{
    public const string LIB_MMF   = "/usr/lib/libmmfplayer.so.0.0.0";
    public const string LIB_FF    = "/usr/lib/gstreamer-1.0/libgstffmpeg.so";
    public const string LIB_OMX   = "/usr/lib/gstreamer-1.0/libgstomx.so";
    public const string LIB_MMPCM = "/usr/lib/gstreamer-1.0/libgstmmpcmsink.so";

    // Verified Samsung QE65S90CATXXH (Tizen 9.0 armv7l) disk baselines
    public const string EXPECTED_MMF_FILE_SHA256   = "ab321fd8e0f5110946a3bc164afc413f18506a7978d66a35e796fc0b48e55f9a";
    public const string EXPECTED_FF_FILE_SHA256    = "bd6b639b326d5fae93bfa593abffc9f7f557c2468de36f57bd906dae5fa74a69";
    public const string EXPECTED_OMX_FILE_SHA256   = "f3f42e5dabba18e246bb381846e91d4739fa8b7493b86a312d2b18758c4b37bd";
    public const string EXPECTED_MMPCM_FILE_SHA256 = "fb3d3b63ef897e3d3a5a95e3b5d62e69bc1cc2897d3aa18de3bb85e64c624961";

    // Verified r-xp segment prefix SHA-256 baselines
    public const int    MMF_RXP_BYTES   = 1286144;
    public const int    FF_RXP_BYTES    = 516096;
    public const int    OMX_RXP_BYTES   = 167936;
    public const int    MMPCM_RXP_BYTES = 49152; // 0xc000
    public const string EXPECTED_MMF_RXP_SHA256   = "a89814dc45c5108fe4333866ae7d04cab0ed3a752b28a124e454d9d94cf74c0c";
    public const string EXPECTED_FF_RXP_SHA256    = "7d10c114576abe14816d29a2d8b6fe77c47c432e80dd581e2832b235720cf975";
    public const string EXPECTED_OMX_RXP_SHA256   = "474e63eef36e1d4dd58cf7d00759b7eec1da361a5ce1e422cd51676cb67e6c06";
    public const string EXPECTED_MMPCM_RXP_SHA256 = "1a8bbbe0dd6f247d3bda67c7debcc458047a6c9c46698404da1f1fed54c53f41";

    // Verified 952 B zero-padding cave in libgstmmpcmsink.so r-xp: 0xba0c..0xbdc3 (between .eh_frame 0xba0c and PT_LOAD[1] 0xbdc4)
    public const uint OFF_MMPCM_CAVE     = 0xba0c;
    public const uint OFF_MMPCM_CAVE_END = 0xbdc4;

    // Layout inside verified 0-xref zero-padding of libmmfplayer.so.0.0.0:
    // file+0x1393e0..0x139da7 (r-xp offset 0x001393e0..0x00139da7, 2504 B)
    // Entire region [0x1393e0 .. 0x139da4) sits within a SINGLE 4 KiB page (0x139000..0x139fff)!
    public const uint OFF_3B_CODE           = 0x1393e0; // 252 B (max 256 B -> 0x1394e0)
    public const uint OFF_3A_CODE           = 0x1394e0; //  56 B (-> 0x139518)
    public const uint OFF_WAIT_MMPCM_CODE   = 0x139518; //  38 B (relocated into 0x139518..0x139540 slack)
    public const uint OFF_INI_CODE          = 0x139540; //  60 B (-> 0x13957c)
    public const uint OFF_TRACKCAP_CODE     = 0x13957c; //  18 B (max  20 B -> 0x139590)
    public const uint OFF_TRACKINFOCAP_CODE = 0x139590; //  12 B (max  16 B -> 0x1395a0)
    public const uint OFF_HDR               = 0x1395a0; // 1612 B (0x64c -> ends at 0x139bec)
    public const int  HDR_LEN               = 1612;
    public const uint OFF_SETARGDUP_CODE    = 0x139bec; //  34 B (g_strdup/gst_util_set_object_arg/g_free wrapper)
    public const uint OFF_ATTACH_PROBE_CODE = 0x139c10; // 102 B (-> 0x139c76)
    public const uint OFF_PROBE_CODE        = 0x139c78; // 304 B (-> 0x139da8, same 4 KiB page)
    public const int  REGION_LEN            = (int)(OFF_PROBE_CODE - OFF_3B_CODE) + 304; // 2504 B

    // Capstone-verified Thumb-2 machine code (Tier 1 + Option 2a live DSP + 3-step hdrSeq seqlock + CodeSetArgDup)
    public static readonly byte[] Code3B = Convert.FromHexString(
        "2DE9F04F85B004460D4616462AF79AFC03900FF2AC1732208046D7F88CA0BFF3" +
        "5B8F1AF0010F09D0D7F8883033B164209847A8F20108B8F1000FEED178680028" +
        "00F05880D7F8088007F25809B8F1000F10D0D9F80020D9F80430D9F808000090" +
        "019620462946A3F7BBFB09F20C09A8F20108EBE7D7F80C8007F29009B8F1000F" +
        "11D0D9F80000C0000430285830B1D9F80410D9F808203B4600F0B8FB09F20C09" +
        "A8F20108EAE70398062803D13A6AD7F8288009E0082803D17A6AD7F8288003E0" +
        "D7F80021D7F82C802AB1686A18B1396B3B4600F09BFBB8F1000F06D0686C20B1" +
        "796B42463B4600F091FB28463946524600F09EFB002005B0BDE8F08F");

    // Capstone-verified Thumb-2 wrapper @ 0x139bec (34 B):
    // void CodeSetArgDup(GObject *obj, const char *prop, const char *val, uint32 *hdr)
    // Always g_strdup's val into writable heap before gst_util_set_object_arg (because libgstreamer 1.22
    // gst_value_deserialize temporarily writes NUL over ')' in-place when parsing "(float)..."!).
    public static readonly byte[] CodeSetArgDup = Convert.FromHexString(
        "F8B504460D461E461046336998470746204629463A4633689847384673699847F8BD");

    public static readonly byte[] Code3A = Convert.FromHexString(
        "0CF40F8E99F8020070284CF42E8999F8030063284CF429892DE9905028A7BA69" +
        "002A05D0686E002802D0F9693B68984700F002B88CF749BE");

    // Capstone-verified Thumb-2 stub @ 0x139518 (38 B), entered from Code3A right after mmpcmsink is created:
    // If HDR+0x54 (mmpcmReady) == 0 on cold boot, yields in 1 ms steps via g_usleep (HDR+0x88) up to 150 ms
    // so inotify+ApplyMmpcmIfMapped finishes BEFORE mmpcmsink enters PAUSED -> set_caps -> alloc_ringbuffer -> FirstFeed.
    public static readonly byte[] CodeWaitMmpcm = Convert.FromHexString(
        "786D60B960B4D7F888503DB19626786D20B94FF47A70A847013EF8D160BCBDE890508CF736BE");

    public static readonly byte[] CodeIni = Convert.FromHexString(
        "17A18A6B002A16D004F628238A6C1A60CA6C5A600A6D9A60CA6B002A02D042F2" +
        "6863E2504A6C002A05D042F280632344086C18605A600020BDE8F08F");

    public static readonly byte[] CodeTrackCap = Convert.FromHexString(
        "034620B92A68202A01DD20222A60206D7047");

    public static readonly byte[] CodeTrackInfoCap = Convert.FromHexString(
        "D8F8D03D202BC8BF20237047");

    // Capstone-verified Thumb-2 helper @ 0x139c10 (102 B): allocates ProbeState via g_malloc0(0x20)
    // and attaches GST_PAD_PROBE_TYPE_BUFFER (4) on slot 4 ("audioconvert") "sink" pad with GDestroyNotify = g_free.
    public static readonly byte[] AttachProbe = Convert.FromHexString(
        "2DE9F04182B004460D461646C035606A30B3296A2B68984707460FB32020EB69" +
        "98478046C8B10660A5F2C0014160616A8160616CC160E16C0161D4F88C104161" +
        "A96B8161A5F2C0014969009138460421EA6B4346D5F804C0E0473846AB689847" +
        "02B0BDE8F081");

    // Capstone-verified Thumb-2 GST_PAD_PROBE_TYPE_BUFFER callback @ 0x139c78 (304 B):
    // Fast-path: exits in 5 instructions when hdrSeq == state->lastGen.
    // Slow-path: seqlock read (dmb ish, skip on odd or s1 != s2), reads channel count on slot 4 sinkpad,
    // updates slot 8 ("volume"), slot 17 ("enabled"), slot 4 ("mix-matrix") via CodeSetArgDup + direct klass->set_caps (or slot 9 "caps" on outputMode switch).
    public static readonly byte[] CodeProbe = Convert.FromHexString(
        "5368D3F88C10D2F800C0614501D1012070472DE9F04F87B0044615460E461F46" +
        "16F0010F40F08080BFF35B8F386A0290786A0390B86A0490F86A0590D7F8F480" +
        "D7F8EC90D7F8F8A0BFF35B8FD7F88C00B04269D12046D7F8CC30984783460028" +
        "62D02E600020019058460021D7F8D030984728B1D7F8E41001AAD7F8D4309847" +
        "0198062802D1029A049907E0082802D1039A049902E0D7F8002105990092E868" +
        "28B121B10A46796B3B46FFF763FF686940B1B8F1000F05D0D7F8F01042463B46" +
        "FFF758FFA86858B3009A1AB1396B3B46FFF750FFA86982450DD0C5F818A02869" +
        "F0B1B9F1000F1BD0D7F8E8104A463B46FFF740FF14E0A868D0F8BC0080B1D7F8" +
        "CC309847804658B1A8680368D3F80C3113B15946424698474046D7F8D8309847" +
        "5846D7F8D8309847012007B0BDE8F08F");

    public static readonly byte[] MmpcmCave = Convert.FromHexString(
        "06EB46094FEA092970470000" +
        "D5F81032DB08022B38BF022307FB03F707EE907A70470000" +
        "D4F81032DB08022B38BF0223D4F82412002908BF4BF6803103FB01F303FB02F340F2E831B3FBF1F3012B38BF01237047");

    public static List<PatchDef> BuildCodePatches()
    {
        return new List<PatchDef>
        {
            // libgstffmpeg.so (3 patches)
            new("ff_truehd",                  LIB_FF,  0x04124a, H("40F0DD86"), H("00F0DDBE")),
            new("ff_dts_1",                   LIB_FF,  0x042012, H("05D0"),     H("00BF")),
            new("ff_dts_2",                   LIB_FF,  0x04201e, H("69D1"),     H("69E0")),

            // libmmfplayer.so.0.0.0 core unlock & mmpcmsink routing (13 patches)
            new("mmf_check_caps",             LIB_MMF, 0x083d84, H("AC4B"),     H("C7E7")),
            new("mmf_truehd_pad",             LIB_MMF, 0x0cef4c, H("7FD1"),     H("00BF")),
            new("mmf_no_2ch_1",               LIB_MMF, 0x063dd0, H("05DC"),     H("00BF")),
            new("mmf_no_2ch_2",               LIB_MMF, 0x063dda, H("40F0EB80"), H("00F0EBB8")),
            new("mmf_s24le",                  LIB_MMF, 0x103424, H("3136"),     H("3234")),
            new("mmf_resamp_univ",            LIB_MMF, 0x063e26, H("4FF4EE42"), H("11E000BF")),
            new("mmf_ret_channels",           LIB_MMF, 0x063e8c, H("0020"),     H("0798")),
            new("mmf_sec_ctl_10_iso",         LIB_MMF, 0x0c56c4, H("DFF86024DFF860340720"), H("0CBF0A200720605013E0")),
            new("mmf_render_tm_1",            LIB_MMF, 0x02ff14, H("08B3"),     H("21E0")),
            new("mmf_render_tm_2",            LIB_MMF, 0x02ff5a, H("0146"),     H("0021")),
            new("mmf_sync_audio",             LIB_MMF, 0x0c5808, H("4EB9"),     H("09E0")),
            new("mmf_setvol_devvol",          LIB_MMF, 0x09f136, H("D4EDB77A"), H("3AE000BF")),
            new("mmf_autoplug_truehd_noini",  LIB_MMF, 0x0b8564,
                H("42F6D453E718E35623B94DE017F9643F002B49D0394628466AF7A4E90028F5D0236844F6C22203930220DFF8503C0321"),
                H("28786F280FD168786D280CD1A878782809D1002E07D0304603A16AF7A4E9002801D0022716E03FE0747275652D686400")),

            // Trampoline hooks (installed AFTER 0-xref code+HDR region is populated!)
            new("mmf_hook_3b",                LIB_MMF, 0x0c5eee, H("9DF719FF"), H("73F077FA")),
            new("mmf_hook_3a",                LIB_MMF, 0x0c5746, H("00F0DC84"), H("73F0CBBE")),
            new("mmf_hook_ini",               LIB_MMF, 0x058e8a, H("BDE8F08F"), H("E0F059BB")),
            new("mmf_hook_track_info_cap",    LIB_MMF, 0x041e0c, H("D8F8D03D"), H("F7F0C0FB")),
            new("mmf_hook_track_cap",         LIB_MMF, 0x0e691e, H("0346206D"), H("52F02DFE")),

            // libgstmmpcmsink.so S24LE frame-alignment & dynamic bit-depth patches (6 patches; installed AFTER MmpcmCave!)
            new("mmpcm_alloc_ringbuf",        LIB_MMPCM, 0x005258, H("38BF400303D34FF4A043"), H("34BF4FF440534FF4C043")),
            new("mmpcm_write_chunk",          LIB_MMPCM, 0x005df4, H("4FEA8629"),             H("05F00AFE")),
            new("mmpcm_adj_dur_1",            LIB_MMPCM, 0x002c48, H("7F0007EE907A"),         H("08F0E6FE00BF")),
            new("mmpcm_adj_dur_2",            LIB_MMPCM, 0x002dc6, H("7F0007EE907A"),         H("08F027FE00BF")),
            new("mmpcm_bpm_1",                LIB_MMPCM, 0x005c08, H("602303FB02F3"),         H("05F012FF00BF")),
            new("mmpcm_bpm_2",                LIB_MMPCM, 0x00605e, H("03FB02F3"),             H("05F0E7FC")),
        };
    }

    public static byte[] BuildInitRegion(byte[] initialHdr)
    {
        if (initialHdr.Length != HDR_LEN)
            throw new ArgumentException($"HDR must be {HDR_LEN} bytes, got {initialHdr.Length}");
        byte[] region = new byte[REGION_LEN];
        Array.Copy(Code3B,           0, region, 0,                                           Code3B.Length);
        Array.Copy(Code3A,           0, region, (int)(OFF_3A_CODE - OFF_3B_CODE),            Code3A.Length);
        Array.Copy(CodeWaitMmpcm,    0, region, (int)(OFF_WAIT_MMPCM_CODE - OFF_3B_CODE),    CodeWaitMmpcm.Length);
        Array.Copy(CodeIni,          0, region, (int)(OFF_INI_CODE - OFF_3B_CODE),           CodeIni.Length);
        Array.Copy(CodeTrackCap,     0, region, (int)(OFF_TRACKCAP_CODE - OFF_3B_CODE),      CodeTrackCap.Length);
        Array.Copy(CodeTrackInfoCap, 0, region, (int)(OFF_TRACKINFOCAP_CODE - OFF_3B_CODE),  CodeTrackInfoCap.Length);
        Array.Copy(initialHdr,       0, region, (int)(OFF_HDR - OFF_3B_CODE),                HDR_LEN);
        Array.Copy(CodeSetArgDup,    0, region, (int)(OFF_SETARGDUP_CODE - OFF_3B_CODE),     CodeSetArgDup.Length);
        Array.Copy(AttachProbe,      0, region, (int)(OFF_ATTACH_PROBE_CODE - OFF_3B_CODE),  AttachProbe.Length);
        Array.Copy(CodeProbe,        0, region, (int)(OFF_PROBE_CODE - OFF_3B_CODE),         CodeProbe.Length);
        return region;
    }

    public static EffectiveDspPlan ComputeEffectiveDsp(DspConfig cfg, AudioOutputState output)
    {
        cfg.Clamp();
        string outMode = cfg.OutputMode;
        if (!cfg.Enabled)
            return new EffectiveDspPlan(false, 0.0, 0.0, false, "auto-mch", "disabled");

        // Fail-safe: when output detection has never succeeded (output.Ok == false),
        // treat as external unless EarcDspMode == "force-dsp" so an eARC AVR never gets unexpected +6 dB gain.
        bool isUnknown = !output.Ok;
        bool isExternal = output.EarcOn || output.ArcOn || output.ExternalSpeaker || isUnknown;
        double baseGainDb = cfg.TvParityGainDb;
        double dialogDb = cfg.TotalDialogBoostDb();
        bool limiter = cfg.LimiterEnabled;

        if (isExternal)
        {
            if (cfg.EarcDspMode == "bit-exact")
                return new EffectiveDspPlan(false, 0.0, 0.0, false, outMode,
                    isUnknown ? "unknown-output-bit-exact" : (output.EarcOn ? "earc-bit-exact" : "external-bit-exact"));
            if (cfg.EarcDspMode == "keep-dsp")
                baseGainDb = 0.0; // Bypass TV-speaker calibration, preserve Dialog Boost / Limiter
        }

        // Preserve bit-exact S24LE fast path when DSP is effectively identity (0 dB gain, 0 dB dialog, limiter off)
        bool needsDsp = baseGainDb > 0.05 || dialogDb > 0.05 || limiter;
        if (!needsDsp)
            return new EffectiveDspPlan(false, 0.0, 0.0, false, outMode, "identity-bit-exact");

        string reason = isExternal
            ? $"external-{cfg.EarcDspMode}"
            : (cfg.NightMode ? "tv-speakers-night-dsp" : "tv-speakers-cinema-dsp");
        return new EffectiveDspPlan(true, baseGainDb, dialogDb, limiter, outMode, reason);
    }

    public static string BuildMixMatrix(int channels, double dialogBoostDb)
    {
        if (channels != 6 && channels != 8)
            throw new ArgumentOutOfRangeException(nameof(channels), "mix-matrix only supported for 6 or 8 channels");
        double d = Math.Clamp(dialogBoostDb, 0.0, 9.0);
        // GStreamer audioconvert enforces strict [-1.0, 1.0]: set FC=1.0, other=10^(-D/20),
        // then compensate downstream volume by *10^(+D/20) for bit-equivalent +D dB on FC!
        float otherGain = (float)Math.Pow(10.0, -d / 20.0);
        if (otherGain > 1.0f) otherGain = 1.0f;

        var rows = new List<string>(channels);
        for (int r = 0; r < channels; r++)
        {
            var cols = new List<string>(channels);
            for (int c = 0; c < channels; c++)
            {
                if (r == c)
                {
                    float g = (r == 2) ? 1.0f : otherGain; // channel 2 = Front Center (FC) in 5.1 & 7.1
                    cols.Add(string.Format(CultureInfo.InvariantCulture, "(float){0:F4}", g));
                }
                else
                {
                    cols.Add("(float)0");
                }
            }
            rows.Add("<" + string.Join(",", cols) + ">");
        }
        return "<" + string.Join(",", rows) + ">";
    }

    public static string BuildDownmixMatrix(int channels, double dialogBoostDb)
    {
        if (channels != 6 && channels != 8)
            throw new ArgumentOutOfRangeException(nameof(channels), "downmix matrix only supported for 6 or 8 channels");
        double d = Math.Clamp(dialogBoostDb, 0.0, 9.0);
        const double invSqrt2 = 0.7071067811865475;
        double fcBoost = Math.Pow(10.0, d / 20.0);
        int surPairs = channels == 8 ? 2 : 1; // 5.1: SL/SR (ch 4,5); 7.1: RL/RR (ch 4,5) + SL/SR (ch 6,7)
        double norm = (1.0 + invSqrt2 * fcBoost + surPairs * invSqrt2) * 1.0002; // 1.0002 guard ensures F4-rounded row sum <= 1.0000

        float gFront  = (float)(1.0 / norm);
        float gCenter = (float)((invSqrt2 * fcBoost) / norm);
        float gSur    = (float)(invSqrt2 / norm);

        string F(float v) => string.Format(CultureInfo.InvariantCulture, "(float){0:F4}", v);
        var rowL = new List<string>(channels);
        var rowR = new List<string>(channels);
        for (int c = 0; c < channels; c++)
        {
            if (c == 0) { rowL.Add(F(gFront));  rowR.Add("(float)0"); }
            else if (c == 1) { rowL.Add("(float)0"); rowR.Add(F(gFront)); }
            else if (c == 2) { rowL.Add(F(gCenter)); rowR.Add(F(gCenter)); }
            else if (c == 3) { rowL.Add("(float)0"); rowR.Add("(float)0"); } // LFE omitted in standard Lo/Ro downmix
            else if (c % 2 == 0) { rowL.Add(F(gSur)); rowR.Add("(float)0"); } // RL (4), SL (6)
            else { rowL.Add("(float)0"); rowR.Add(F(gSur)); }                 // RR (5), SR (7)
        }
        return "<<" + string.Join(",", rowL) + ">,<" + string.Join(",", rowR) + ">>";
    }

    public static byte[] BuildHdr(
        uint mmfBase,
        uint hdrMuseAddr,
        MuseSymbols syms,
        DspConfig cfg,
        EffectiveDspPlan plan,
        bool mmpcmReady = true,
        uint hdrSeq = 2u)
    {
        cfg.Clamp();
        byte[] buf = new byte[HDR_LEN];
        using var ms = new MemoryStream(buf);
        using var bw = new BinaryWriter(ms);

        // StringPool starts at +0x108 (immediately after 72-byte Live Probe Table @ +0xc0..+0x107).
        // Add ALL fixed/constant strings FIRST in deterministic order so CreateTable & PropTable string addresses
        // remain 100% immutable across UpdateLiveHdr calls!
        int strCursor = 0x108;
        var strCache = new Dictionary<string, uint>(StringComparer.Ordinal);
        uint AddStr(string s)
        {
            if (strCache.TryGetValue(s, out uint existing)) return existing;
            uint addr = hdrMuseAddr + (uint)strCursor;
            byte[] bytes = Encoding.ASCII.GetBytes(s);
            if (strCursor + bytes.Length + 1 > buf.Length)
                throw new InvalidOperationException($"HDR StringPool overflow at {strCursor} + {bytes.Length + 1} > {buf.Length}");
            Array.Copy(bytes, 0, buf, strCursor, bytes.Length);
            buf[strCursor + bytes.Length] = 0;
            strCursor += bytes.Length + 1;
            strCache[s] = addr;
            return addr;
        }

        // Fixed/deterministic constant strings first
        uint mixMatrixPropPtr = AddStr("mix-matrix");
        uint volumePropPtr    = AddStr("volume");
        uint capsPropPtr      = AddStr("caps");
        uint enabledPropPtr   = AddStr("enabled");
        uint truePtr          = AddStr("true");
        uint falsePtr         = AddStr("false");
        uint ditheringPropPtr = AddStr("dithering");
        uint zeroStrPtr       = AddStr("0");
        uint sinkStrPtr       = AddStr("sink");
        uint channelsStrPtr   = AddStr("channels");
        uint emptyMxPtr       = AddStr("<>");
        uint frPropPtr        = AddStr("fast-rendering");
        uint capsS24Ptr       = AddStr("audio/x-raw,format=S24LE,layout=interleaved");
        uint capsF32AutoPtr   = AddStr("audio/x-raw,format=F32LE,layout=interleaved");
        uint capsF32DownPtr   = AddStr("audio/x-raw,format=F32LE,layout=interleaved,channels=2");

        // Pre-populate CreateTable factory/name strings so their addresses never move
        AddStr("vab-vol");
        AddStr("rglimiter");
        AddStr("vab-lim");
        AddStr("audioconvert");
        AddStr("vab-conv2");
        AddStr("capsfilter");
        AddStr("vab-caps-s24");

        bool isStereoDownmix = string.Equals(plan.OutputMode, "stereo-downmix", StringComparison.Ordinal);

        // Option 2a: When enabled, ALWAYS instantiate all 4 DSP slots so Bit-Exact (volume=1.0, rglimiter.enabled=false,
        // mix-matrix=<>, vab-conv2 dithering=0) is mathematically 24-bit exact (S24LE -> F32LE -> S24LE) and ALL presets,
        // Extra Dialog +3 dB, Gain, Limiter, and Auto MCH <-> Stereo Downmix switch live in 0 ms via Tier 1 probe!
        bool runCode3B = cfg.Enabled;
        var creates = runCode3B
            ? new (uint slot, string factory, string name)[]
            {
                (8,  "volume",       "vab-vol"),
                (17, "rglimiter",    "vab-lim"),
                (15, "audioconvert", "vab-conv2"),
                (16, "capsfilter",   "vab-caps-s24"),
            }
            : Array.Empty<(uint slot, string factory, string name)>();

        uint slot9CapsPtr = isStereoDownmix ? capsF32DownPtr : capsF32AutoPtr;
        bool limActive = plan.EnableDsp && plan.LimiterEnabled;
        uint limValPtr = limActive ? truePtr : falsePtr;

        var staticProps = new List<(uint slot, uint propPtr, uint valPtr)>(4);
        if (runCode3B)
        {
            staticProps.Add((9,  capsPropPtr,      slot9CapsPtr));
            staticProps.Add((17, enabledPropPtr,   limValPtr));
            staticProps.Add((15, ditheringPropPtr, zeroStrPtr));
            staticProps.Add((16, capsPropPtr,      capsS24Ptr));
        }

        // Variable strings follow fixed strings in StringPool
        uint mx6Ptr = emptyMxPtr;
        uint mx8Ptr = emptyMxPtr;
        uint volBasePtr;
        uint volDialogPtr;

        if (plan.EnableDsp)
        {
            double baseLinear = Math.Clamp(Math.Pow(10.0, plan.BaseGainDb / 20.0), 0.0, 10.0);
            volBasePtr = AddStr(baseLinear.ToString("F6", CultureInfo.InvariantCulture));

            if (isStereoDownmix)
            {
                mx6Ptr = AddStr(BuildDownmixMatrix(6, plan.DialogBoostDb));
                mx8Ptr = AddStr(BuildDownmixMatrix(8, plan.DialogBoostDb));
                // Clean channel-aware parity: +6 dB stereo / +8 dB MCH when TV parity is active, safe under -6.02 dBFS rglimiter
                double mchParityDb = plan.BaseGainDb > 0.05 ? (plan.BaseGainDb + 2.0) : 0.0;
                const double invSqrt2 = 0.7071067811865475;
                double normRatio = plan.DialogBoostDb > 0.05
                    ? (1.0 + invSqrt2 * Math.Pow(10.0, plan.DialogBoostDb / 20.0) + invSqrt2) / (1.0 + 2.0 * invSqrt2)
                    : 1.0;
                double dialogLinear = Math.Clamp(Math.Pow(10.0, mchParityDb / 20.0) * normRatio, 0.0, 10.0);
                volDialogPtr = AddStr(dialogLinear.ToString("F6", CultureInfo.InvariantCulture));
            }
            else if (plan.DialogBoostDb > 0.05)
            {
                mx6Ptr = AddStr(BuildMixMatrix(6, plan.DialogBoostDb));
                mx8Ptr = AddStr(BuildMixMatrix(8, plan.DialogBoostDb));
                double dialogLinear = Math.Clamp(Math.Pow(10.0, (plan.BaseGainDb + plan.DialogBoostDb) / 20.0), 0.0, 10.0);
                volDialogPtr = AddStr(dialogLinear.ToString("F6", CultureInfo.InvariantCulture));
            }
            else
            {
                volDialogPtr = volBasePtr;
            }
        }
        else
        {
            // Bit-Exact 24-bit identity (or Bit-Exact Stereo 2.0 Downmix)
            volBasePtr = AddStr("1.000000");
            volDialogPtr = volBasePtr;
            if (isStereoDownmix)
            {
                mx6Ptr = AddStr(BuildDownmixMatrix(6, 0.0));
                mx8Ptr = AddStr(BuildDownmixMatrix(8, 0.0));
            }
        }

        uint frValPtr = cfg.FastRenderingMs > 0
            ? AddStr(((long)cfg.FastRenderingMs * 1_000_000L).ToString(CultureInfo.InvariantCulture))
            : 0u;

        // Header @ +0x00..+0x57
        bw.Write(syms.FnSetArg);                    // +0x00
        bw.Write(runCode3B ? 1u : 0u);              // +0x04
        bw.Write((uint)creates.Length);             // +0x08
        bw.Write((uint)staticProps.Count);          // +0x0c
        bw.Write(syms.FnStrdup);                    // +0x10
        bw.Write(syms.FnFree);                      // +0x14
        bw.Write(frValPtr);                         // +0x18
        bw.Write(frPropPtr);                        // +0x1c
        bw.Write(mx6Ptr);                           // +0x20
        bw.Write(mx8Ptr);                           // +0x24
        bw.Write(volDialogPtr);                     // +0x28
        bw.Write(volBasePtr);                       // +0x2c
        bw.Write(mixMatrixPropPtr);                 // +0x30
        bw.Write(volumePropPtr);                    // +0x34

        // INI in-RAM override fields @ +0x38..+0x53 (eliminates /hal/etc/multimedia/mmfw_player.ini bind mount!)
        bw.Write(1u); // +0x38 enableIniOverride = 1 (always route pcmaudiosink -> mmpcmsink while active)
        bw.Write(cfg.VodBufferTuning ? cfg.HttpMaxRingBufferBytes : 0u); // +0x3c
        ulong bufTimeBits = cfg.VodBufferTuning
            ? (ulong)BitConverter.DoubleToInt64Bits(cfg.HttpBufferingTimeSec * 1000.0)
            : 0UL;
        bw.Write((uint)(bufTimeBits & 0xffffffffUL)); // +0x40 httpBufTimeLo
        bw.Write((uint)(bufTimeBits >> 32));          // +0x44 httpBufTimeHi

        byte[] sinkName = new byte[12];
        Encoding.ASCII.GetBytes("mmpcmsink").CopyTo(sinkName, 0);
        bw.Write(sinkName); // +0x48..+0x53 ("mmpcmsink\0\0\0")
        bw.Write(mmpcmReady ? 1u : 0u); // +0x54..+0x57 mmpcmReady handshake flag

        // CreateTable @ +0x58 (up to 4 * 12 B = 48 B -> +0x58..+0x87)
        ms.Position = 0x58;
        foreach (var c in creates)
        {
            bw.Write(c.slot);
            bw.Write(AddStr(c.factory));
            bw.Write(AddStr(c.name));
        }

        ms.Position = 0x88;
        bw.Write(syms.FnUsleep); // +0x88..+0x8b g_usleep for cold-boot CodeWaitMmpcm & Code3B seqlock wait
        bw.Write(hdrSeq);        // +0x8c..+0x8f hdrSeq 3-step seqlock counter (even = stable, odd = writing)

        // PropTable @ +0x90 (4 * 12 B = 48 B -> +0x90..+0xbf)
        ms.Position = 0x90;
        foreach (var p in staticProps)
        {
            bw.Write(p.slot);
            bw.Write(p.propPtr);
            bw.Write(p.valPtr);
        }

        // Live Probe Table @ +0xc0..+0x107 (18 * 4 B = 72 B)
        ms.Position = 0xc0;
        bw.Write(syms.FnGetStaticPad);              // +0xc0
        bw.Write(syms.FnAddProbe);                  // +0xc4
        bw.Write(syms.FnObjUnref);                  // +0xc8
        bw.Write(syms.FnGetCurrCaps);               // +0xcc
        bw.Write(syms.FnCapsGetStruct);             // +0xd0
        bw.Write(syms.FnStructGetInt);              // +0xd4
        bw.Write(syms.FnMiniObjUnref);              // +0xd8
        bw.Write(syms.FnMalloc0);                   // +0xdc
        bw.Write(sinkStrPtr);                       // +0xe0
        bw.Write(channelsStrPtr);                   // +0xe4
        bw.Write(capsPropPtr);                      // +0xe8
        bw.Write(slot9CapsPtr);                     // +0xec
        bw.Write(enabledPropPtr);                   // +0xf0
        bw.Write(limValPtr);                        // +0xf4
        bw.Write(isStereoDownmix ? 1u : 0u);        // +0xf8 outputModeId (0 = auto-mch, 1 = stereo-downmix)
        bw.Write((mmfBase + OFF_PROBE_CODE) | 1u);  // +0xfc probeFnAddr (Thumb bit 0 set!)
        bw.Write(emptyMxPtr);                       // +0x100 emptyMxPtr ("<>")
        bw.Write(0u);                               // +0x104 reserved

        return buf;
    }

    private static byte[] H(string hex) => Convert.FromHexString(hex);
}
