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
    public string SoundMode { get; set; } = "cinema";       // "cinema" | "dialog" | "night" | "original"
    public string CinemaStyle { get; set; } = "spatial-ai"; // "spatial-ai" | "spatial-smooth" | "amplify-3d" | "living-room" | "3d-surround" | "pure"
    public string NightStyle { get; set; } = "deep";        // "deep" (SM=1 + AV=1 + EQ) | "spatial" (SM=5 + AI=1 + AV=1 + Vocal) | "gentle" (SM=1 + AV=0 + EQ)
    public double TvParityGainDb { get; set; } = 6.0;    // 0.0 .. 9.0 dB (exclusively for SW mmpcmsink on TV Speakers)
    public double DialogBoostDb { get; set; } = 0.0;     // 0.0 .. 9.0 dB (discrete FC via mix-matrix on SW 5.1/7.1; AI vocal filter / C500 EQ on TV HW/PP/2.0)
    public bool ExtraDialog { get; set; } = false;       // +3.0 dB extra dialog boost toggle (clamped to 9.0 dB total)
    public bool LimiterEnabled { get; set; } = true;     // rglimiter (0.000% THD below -6.02 dBFS)
    public bool NightMode { get; set; } = false;         // DNSE AutoVolume Night (RAM-only save_type=0) + SW limiter/+3 dB FC
    public string EarcDspMode { get; set; } = "bit-exact"; // "bit-exact" | "keep-dsp" | "force-dsp"
    public string OutputMode { get; set; } = "auto-mch";   // "auto-mch" | "stereo-downmix"
    public string TvDspGuardMode { get; set; } = "full";   // "full" | "keep-tone" | "off"
    public int FastRenderingMs { get; set; } = 60;        // 0 | 40 | 60 | 80 (strictly <= 80 ms per libgstmmpcmsink; max-lateness calls NOPped so 60 ms pre-buffers DEC0 with unlimited max-lateness)
    public bool VodBufferTuning { get; set; } = true;    // 64 MB ring buffer + 5.0 s buffering time via in-RAM code_ini
    public uint HttpMaxRingBufferBytes { get; set; } = 67108864; // 64 MB
    public double HttpBufferingTimeSec { get; set; } = 5.0;      // 5.0 s -> 5000.0 ms
    public bool Ac3DialogBoost { get; set; } = true;             // Route plain audio/x-ac3 to ffdec_ac3 -> mmpcmsink on TV speakers for discrete FC boost
    public bool Eac3DialogBoost { get; set; } = false;           // Opt-in (TV speakers only): route audio/x-eac3 to ffdec_eac3 -> mmpcmsink for discrete FC boost
    public bool HdmiPassthrough { get; set; } = false;           // Opt-in (default OFF): RAM-only HDMI-IN -> eARC passthrough (EDID + HMON loopback)
    public bool HdmiPassthroughEdid { get; set; } = true;        // Sub-option (default ON when HdmiPassthrough enabled): inject DTS/DTS-HD/DTS:X into HDMI 2.0 & 2.1FS EDID
    public string HwSpatialMode { get; set; } = "off";           // Opt-in (default OFF, fail-closed): "off" | "v2b-atmos" | "v14-hbr" | "v14-pcm512"
    public bool HwSpatialAutoFallback { get; set; } = true;      // Instant fail-closed fallback to Layer-0A mmpcmsink on any unmet invariant
    public int HwAudioDelayMs { get; set; } = 0;                 // -150..+150 ms A/V sync offset for V2b/V14 HW spatial path

    public void Clamp()
    {
        if (SoundMode != "cinema" && SoundMode != "dialog" && SoundMode != "night" && SoundMode != "original")
            SoundMode = NightMode ? "night" : "cinema";

        // Keep NightMode & SoundMode consistent (also supports legacy configs setting nightMode=true without soundMode)
        if (SoundMode == "night")
            NightMode = true;
        else if (SoundMode == "original")
            NightMode = false;
        else if (NightMode)
            SoundMode = "night";

        if (CinemaStyle != "spatial-ai" && CinemaStyle != "spatial-smooth" &&
            CinemaStyle != "living-room" && CinemaStyle != "3d-surround" && CinemaStyle != "amplify-3d" && CinemaStyle != "pure")
            CinemaStyle = "spatial-ai";

        if (NightStyle != "deep" && NightStyle != "spatial" && NightStyle != "gentle")
            NightStyle = "deep";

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
        if (HttpMaxRingBufferBytes > 134217728) HttpMaxRingBufferBytes = 134217728;

        if (double.IsNaN(HttpBufferingTimeSec) || double.IsInfinity(HttpBufferingTimeSec)) HttpBufferingTimeSec = 5.0;
        HttpBufferingTimeSec = Math.Clamp(HttpBufferingTimeSec, 1.0, 15.0);

        if (HwSpatialMode == "v2b-ms12") HwSpatialMode = "v2b-atmos";
        if (HwSpatialMode != "off" && HwSpatialMode != "v2b-atmos" && HwSpatialMode != "v14-hbr" && HwSpatialMode != "v14-pcm512")
            HwSpatialMode = "off";
        HwAudioDelayMs = Math.Clamp(HwAudioDelayMs, -150, 150);
    }

    public double TotalDialogBoostDb() =>
        Math.Clamp(DialogBoostDb + (ExtraDialog ? 3.0 : 0.0), 0.0, 9.0);

    public double EffectiveSwDialogBoostDb()
    {
        if (SoundMode == "original") return 0.0;
        double baseDialog = DialogBoostDb;
        if (SoundMode == "night")
            baseDialog = Math.Max(baseDialog, 3.0);
        return Math.Clamp(baseDialog + (ExtraDialog ? 3.0 : 0.0), 0.0, 9.0);
    }

    public string Fingerprint()
    {
        string baseFp = Compat.Invariant(
            $"{Enabled}|{SoundMode}|{CinemaStyle}|{NightStyle}|{TvParityGainDb:F2}|{DialogBoostDb:F2}|{ExtraDialog}|{LimiterEnabled}|{NightMode}|{EarcDspMode}|{OutputMode}|{TvDspGuardMode}|{FastRenderingMs}|{VodBufferTuning}|{HttpMaxRingBufferBytes}|{HttpBufferingTimeSec:F2}|{Ac3DialogBoost}|{Eac3DialogBoost}|{HdmiPassthrough}|{HdmiPassthroughEdid}");
        if (HwSpatialMode == "off" && HwSpatialAutoFallback && HwAudioDelayMs == 0)
            return baseFp;
        return Compat.Invariant($"{baseFp}|{HwSpatialMode}|{HwSpatialAutoFallback}|{HwAudioDelayMs}");
    }
}

public sealed record EffectiveDspPlan(
    bool EnableDsp,
    double BaseGainDb,
    double DialogBoostDb,
    bool LimiterEnabled,
    string OutputMode,
    string Reason,
    bool ForceSwAc3 = false,
    bool ForceSwEac3 = false);

public static class Trampoline
{
    public const string LIB_MMF   = "/usr/lib/libmmfplayer.so.0.0.0";
    public const string LIB_FF    = "/usr/lib/gstreamer-1.0/libgstffmpeg.so";
    public const string LIB_OMX   = "/usr/lib/gstreamer-1.0/libgstomx.so";
    public const string LIB_MMPCM = "/usr/lib/gstreamer-1.0/libgstmmpcmsink.so";
    public const string LIB_GST   = "/usr/lib/libgstreamer-1.0.so.0";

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
    // file+0x1393e0..0x139da6 (r-xp offset 0x001393e0..0x00139da6, 2502 B < 0x139da8)
    // Entire region [0x1393e0 .. 0x139da6) sits within a SINGLE 4 KiB page (0x139000..0x139fff, 0 new COW pages)!
    public const uint OFF_3B_CODE           = 0x1393e0; // 168 B (-> 0x139488; conditional spatial ES bypass via HDR+0x7c)
    public const uint OFF_SETARGDUP_CODE    = 0x139488; //  34 B (-> 0x1394aa; +2 B pad -> 0x1394ac)
    public const uint OFF_AUTOPLUG_AC3_CODE = 0x1394ac; //  68 B (Option A/B AC-3 & E-AC-3 OMX skip helper -> 0x1394f0)
    public const uint OFF_3A_CODE           = 0x1394f0; //  52 B (-> 0x139524; conditional spatial attach via HDR+0x7c)
    public const uint OFF_WAIT_MMPCM_CODE   = 0x139524; //  38 B (-> 0x13954a; +2 B pad -> 0x13954c)
    public const uint OFF_INI_CODE          = 0x13954c; //  52 B (-> 0x139580; tightened cbz)
    public const uint OFF_TRACKCAP_CODE     = 0x139580; //  18 B (-> 0x139592; +2 B pad -> 0x139594)
    public const uint OFF_TRACKINFOCAP_CODE = 0x139594; //  12 B (-> 0x1395a0 == OFF_HDR)
    public const uint OFF_HDR               = 0x1395a0; // 1312 B (0x520 -> ends at 0x139ac0; HDR+0x104 @ 0x1396a4 preserved!)
    public const int  HDR_LEN               = 1312;
    public const int  HDR_CREATE_TABLE_OFF  = 0x4e0;    // 5 * 12 B = 60 B -> +0x4e0..+0x51b (inside HDR_LEN = 0x520)
    public const int  HDR_CREATE_TABLE_MAX  = 5;
    public const uint OFF_3B_HELPER_CODE    = 0x139ac0; // 266 B (-> 0x139bca; [M1] GList splice + [M2] 1.0/2.0 rglimiter=false + ch 1..8 dispatch)
    public const uint OFF_ATTACH_PROBE_CODE = 0x139bcc; // 112 B (-> 0x139c3c)
    public const uint OFF_PROBE_CODE        = 0x139c3c; // 362 B (-> 0x139da6, same 4 KiB page < 0x139da8)
    public const int  REGION_LEN            = (int)(OFF_PROBE_CODE - OFF_3B_CODE) + 362; // 2502 B

    // Compact self-contained single-page HDR layout for firmwares with tighter r-xp tail zero-caves
    // (e.g. 2024 S85D T-PTMDAKUC-0090: seg_end=0x13943c..0x139da8 = 2,412 B < 2,502 B):
    //   - Pre-HDR code:  448 B (0x000..0x1c0, unchanged)
    //   - Compact HDR: 1,184 B (0x4a0; StringPool +0x120..+0x463, CreateTable @ +0x464..+0x49f)
    //   - Post-HDR code: 742 B (Code3BHelper @ +0x660, AttachProbe @ +0x76c, CodeProbe @ +0x7dc..+0x946)
    //   - Total COMPACT_REGION_LEN = 2,374 B (0x946), fitting inside a single 4 KiB page with 34..38 B cave headroom on S85D.
    public const int  COMPACT_HDR_CREATE_TABLE_OFF = 0x464;
    public const int  COMPACT_HDR_LEN              = 0x4a0; // 1,184 B (16-byte aligned)
    public const int  COMPACT_REGION_LEN           = (int)(OFF_HDR - OFF_3B_CODE) + COMPACT_HDR_LEN + 268 + 112 + 362; // 2,374 B

    // Verified 4-byte writable rw-p cell immediately past .bss end (0x14c430; on-disk ELF shdr table offset 0x13c430,
    // strictly before glibc dl-minimal-malloc @ 0x14c778; restored byte-for-byte to disk bytes on RestoreToStock!)
    public const uint OFF_SW_CHANNELS_RW    = 0x14c430;
    public const uint OFF_SW_CHANNELS_DISK  = 0x13c430;
    public static readonly byte[] EXPECTED_SW_CHANNELS_STOCK = Compat.FromHexString("44D50100");

    // Capstone-verified Thumb-2 machine code @ 0x1393e0 (168 B):
    // 0-overhead no-op when HDR+0x7c (spatialAttachFnAddr) == 0; otherwise calls CodeSpatialAttach(0, GstCaps*, HDR)
    // and skips swSetup + DSP chain cleanly when returning 1 (raw ES Tap for TrueHD/DTS).
    // Relocated call sites: bl swSetup @ +0x26, bl audiobinCreateHelper @ +0x68, bl CodeSetArgDup @ 0x139488.
    public static readonly byte[] Code3B = Compat.FromHexString(
        "2DE9F04F85B004460D4616460FF2B017FB6F43B1002008993A46984700283FD1" +
        "2046294632462AF78DFC039032208046D7F88C00BFF35B8FC00707D5D7F88830" +
        "23B164209847B8F10108F1D1786838B3B86870B1804607F2E049B9E80C10CDF8" +
        "00C0019620462946A3F7BAFBB8F10108F3D1F86870B1804607F29009B9E80700" +
        "C0000430285810B13B4600F00DF8B8F10108F3D128463946039A334600F020FB" +
        "002005B0BDE8F08F");

    // Capstone-verified Thumb-2 wrapper @ 0x139488 (34 B):
    // void CodeSetArgDup(GObject *obj, const char *prop, const char *val, uint32 *hdr)
    // Always g_strdup's val into writable heap before gst_util_set_object_arg (because libgstreamer 1.22
    // gst_value_deserialize temporarily writes NUL over ')' in-place when parsing "(float)..."!).
    public static readonly byte[] CodeSetArgDup = Compat.FromHexString(
        "F8B504460D461E461046336998470746204629463A4633689847384673699847F8BD");

    // Capstone- & emulator-verified Thumb-2 helper @ 0x139ac0 (266 B; 4x bl -> CodeSetArgDup @ 0x139488):
    // 1) [M1] Stage 1: in-place doubly-linked GList splice moving slot 7 (vab-split) right BEFORE slot 13 (audioresample)
    //    (immediately after slot 9 F32LE interleaved) when both exist — ~51x fewer audioresample calls on 96/192 kHz TrueHD!
    // 2) Dispatches ch 6/8 -> empty "<>" initial mix-matrix (deferred to CodeProbe on buffer #1 so stale container
    //    metadata e.g. 6ch on 7.1 TrueHD never triggers GstAudioConverter "Invalid mix matrix row size" stall!),
    //    ch 5/3/4/other to explicit (mx, vol, slot9Pad6), sets slot 9 override for 3/4/5ch, slot 4 & slot 8.
    // 3) [M2]: sets slot 17 (rglimiter) enabled="false" (HDR+0x84) for 1.0/2.0 streams, else limValPtr (HDR+0xf4).
    // 4) Calls AttachProbe(slots, hdr, in_ch!=0 ? 1 : 0) so CodeProbe populates *swChPtr + exact mix-matrix on buffer #1.
    public static readonly byte[] Code3BHelper = Compat.FromHexString(
        "2DE9F04704460D4616460BB318680023002704F2680104F2380248B1D0F80080" +
        "884508BF0346904508BF07464068F4E773B16FB1986858B1B96849B17A689A42" +
        "06D04A6002B191604760B8607B609F6000208146062E18BF082E05D1D5F80071" +
        "00BFD5F828801AE0052E02D1D5F80C7103E0032E06D1D5F81871D5F82880D5F8" +
        "14910CE0042E06D1D5F81C71D5F81081D5F8149103E0D5F80071D5F82C80B9F1" +
        "000F07D0E06C28B1D5F8E8104A462B46FFF78AFC37B1606A20B1296B3A462B46" +
        "FFF782FCB8F1000F06D0606C20B1696B42462B46FFF778FCD4F88C0058B1D5F8" +
        "F010D5F8F420731E012B98BFD5F884202B46FFF769FC204629460122002E08BF" +
        "002200F003F8BDE8F087");

    // Capstone-verified Thumb-2 stub @ 0x1394f0 (52 B):
    // Checks sb[2..3] == "pc" (mmpcmsink); when HDR+0x7c (spatialAttachFnAddr) != 0, calls CodeSpatialAttach(slots, caps, HDR)
    // and skips mmpcmsink fast-rendering / CodeWaitMmpcm if fakesink was attached (cbnz -> CodeWaitMmpcm+0x1e pop/b.w).
    public static readonly byte[] Code3A = Compat.FromHexString(
        "0CF4078EB9F8020046F2703188424CF424892DE9905026A7FB6F23B128460199" +
        "3A469847A8B9BA6922B1686E10B1F9693B689847");

    // Capstone-verified Thumb-2 helper @ 0x1394ac (68 B), entered via b.w from mmf_autoplug_truehd_noini:
    // Checks HDR+0x104 bitmask (r3 -> callee-saved r7):
    //   bit 0 (0x1): match "x-ac3"  with [r0+5] != '_' (rejects DRM audio/x-ac3_tz)
    //   bit 1 (0x2): match "x-eac3" with [r0+6] != '_' (rejects DRM audio/x-eac3_tz)
    // Exits via b.w 0xb85b8 (r7=2, skip OMX -> ffdec_ac3/ffdec_eac3) or b.w 0xb860c (allow OMX).
    public static readonly byte[] CodeAutoplugAc3 = Compat.FromHexString(
        "1F46FA0707D530460AA1E9F608EA10B141795F2909D1BA070AD5304607A1E9F6" +
        "FEE928B181795F2902D002277FF76EB87FF796B8782D616333000000782D6561" +
        "63330000");

    // Capstone-verified Thumb-2 stub @ 0x139524 (38 B), entered by fall-through from Code3A right after mmpcmsink is created:
    // If HDR+0x54 (mmpcmReady) == 0 on cold boot, yields in 1 ms steps via g_usleep (HDR+0x88) up to 150 ms
    // so inotify+ApplyMmpcmIfMapped finishes BEFORE mmpcmsink enters PAUSED -> set_caps -> alloc_ringbuffer -> FirstFeed.
    public static readonly byte[] CodeWaitMmpcm = Compat.FromHexString(
        "786D60B960B4D7F888503DB19626786D20B94FF47A70A847013EF8D160BCBDE890508CF730BE");

    public static readonly byte[] CodeIni = Compat.FromHexString(
        "14A18A6B9AB104F628238A6C1A60CA6C5A600A6D9A6042F268632344CA6B0AB1" +
        "1A601A614A6C12B1086C9861DA610020BDE8F08F");

    public static readonly byte[] CodeTrackCap = Compat.FromHexString(
        "034620B92A68202A01DD20222A60206D7047");

    public static readonly byte[] CodeTrackInfoCap = Compat.FromHexString(
        "D8F8D03D202BC8BF20237047");

    // Capstone-verified Thumb-2 helper @ 0x139bcc (112 B): allocates ProbeState via g_malloc0(0x20)
    // and attaches GST_PAD_PROBE_TYPE_BUFFER (0x10) on slot 4 ("audioconvert") "sink" pad with GDestroyNotify = g_free.
    public static readonly byte[] AttachProbe = Compat.FromHexString(
        "2DE9F04182B004460D461646606A60B3D5F8E010D5F8C0309847074628B32020" +
        "D5F8DC3098478046D8B106604560616A8160616CC160E16C0161D4F88C104161" +
        "D5F8F810002E01D14FF0FF3181616969009138461021D5F8FC204346D5F8C4C0" +
        "E0473846D5F8C830984702B0BDE8F081");

    // 18-byte retired CodeProbe stub @ 0x139c3c..0x139c4d: identical to CodeProbe[0..18] except
    // bytes +12..+15 (01D1 0120 = bne +2; movs r0, #1) are replaced with (00BF 0220 = nop; movs r0, #2 = GST_PAD_PROBE_REMOVE).
    // Preserved across live teardown when libgstmmpcmsink.so is mapped so any active/paused pad probe self-removes safely.
    public static readonly byte[] CodeProbeRetiredStub = Compat.FromHexString(
        "5368D3F88C10D2F800C0614500BF02207047");
    public static readonly byte[] CodeProbeRetirePatch = Compat.FromHexString("00BF0220");

    // Capstone- & emulator-verified Thumb-2 GST_PAD_PROBE_TYPE_BUFFER callback @ 0x139c3c (362 B; 4x bl -> CodeSetArgDup @ 0x139488):
    // Fast-path: exits in 5 instructions when hdrSeq == state->lastGen.
    // Slow-path: seqlock LDM/STM HDR snapshot (dmb ish, skip on odd or s1 != s2), reads channel count on slot 4 sinkpad,
    // writes live in_ch into *swChPtr (rw-p), dispatches ch 6/8/5/3/4/other (explicit 6x3/6x4/6x5/6x6/8x8;
    // [M2] forces rglimiter enabled="false" via HDR+0x84 on 1.0/2.0 other branch), updates slot 8/17/4 via CodeSetArgDup
    // + direct klass->set_caps (or slot 9 "caps" on outputMode switch).
    public static readonly byte[] CodeProbe = Compat.FromHexString(
        "5368D3F88C10D2F800C0614501D1012070472DE9F04F8DB0044615460E461F46" +
        "16F0010F40F09D80BFF35B8F0DF2080807F2200C9CE80F00A8E80F0007F20C1C" +
        "9CE80F0288E80F02D7F8F480D7F8EC90D7F8F8A0BFF35B8FD7F88C00B04240F0" +
        "80802046D7F8CC3098478346002800F078802E600020019058460021D7F8D030" +
        "984728B1D7F8E41001AAD7F8D43098470198D7F8083103B118604B46062801D1" +
        "029A02E0082802D1039A049914E0052801D1069A02E0032803D1099A0499089B" +
        "0AE0042803D10A9A0799089B04E0D7F800210599D7F8848000920B93E86828B1" +
        "21B10A46796B3B46FFF7B0FB686940B1B8F1000F05D0D7F8F01042463B46FFF7" +
        "A5FBA86848B3009A1AB1396B3B46FFF79DFBA86982450BD0C5F818A02869E0B1" +
        "0B9AD2B1D7F8E8103B46FFF78FFB14E0A868D0F8BC0080B1D7F8CC3098478046" +
        "58B1A8680368D3F80C3113B15946424698474046D7F8D83098475846D7F8D830" +
        "984701200DB0BDE8F08F");

    // Verified 1,796 B executable (PF_R|PF_X) zero-padding cave in libgstreamer-1.0.so.0 r-xp tail: 0x0e6020..0x0e6724
    // (Single 4 KiB page 0x0e6000..0x0e6fff; always mapped in muse-server from process start, 696 B headroom!)
    public const uint OFF_GST_SPATIAL_CAVE     = 0x0e6020u;
    public const uint OFF_GST_SPATIAL_CAVE_END = 0x0e6724u;
    public const uint SPATIAL_ATTACH_REL       = 0x000u;
    public const uint SPATIAL_TAP_REL          = 0x260u;
    public const uint SPATIAL_TABLE_REL        = 0x3d4u;
    public const int  SPATIAL_TABLE_LEN        = 0x078;  // 120 B (9 fn ptrs + 10 inline strings)
    public const int  SPATIAL_CAVE_LEN         = (int)SPATIAL_TABLE_REL + SPATIAL_TABLE_LEN; // 1,100 B <= 1,796 B

    // Dedicated 4-byte retired CodeSpatialTap stub (movs r0, #2 = GST_PAD_PROBE_REMOVE; bx lr):
    // NEVER reuse CodeProbeRetiredStub on CodeSpatialTap (CodeSpatialTap's user_data+4 is codecId 1..3, not HDR*!).
    // Atomically replaces the 4-byte push.w entry under multi-thread SIGSTOP + 220 ms drain with zero memory reads.
    public static readonly byte[] CodeSpatialTapRetiredStub = Compat.FromHexString("02207047");

    // Capstone-verified Thumb-2 CodeSpatialAttach (608 B @ +0x000) + CodeSpatialTap (372 B @ +0x260) = 980 B:
    // Unified 3-mode entry CodeSpatialAttach(mode_or_slots [r0], GstCaps *caps [r1], uint32 *hdr [r2]):
    //   r0==0 (Code3B): returns 1 if Spatial ES (audio/x-true-hd or audio/x-dts) & shm openable, else 0 (Layer 0A).
    //   r0==1 (autoplug-select): returns 1 (GST_AUTOPLUG_SELECT_EXPOSE) for Spatial ES (rejecting >48kHz in V2b), else 0.
    //   r0>=0x1000 (Code3A slots): mmaps /dev/shm/vab_es_ring (VSP1 LE 0x31505356, readyState>=2), rejects non-8ch LPCM
    //     in v14-pcm512, creates fakesink (sync=true, qos=false, max-lateness=-1, ts-offset=shm+0x60), attaches wrap-safe
    //     ESPK BUFFER|EVENT_DOWNSTREAM|EVENT_FLUSH (0x150) pad probe (with live shm+0x58 delaySeq ts-offset refresh,
    //     clean munmap on errors & shm+0x70==0 GST_PAD_PROBE_REMOVE self-retire), unrefs & swaps [slots+0x64].
    public static readonly byte[] CodeSpatialCave = Compat.FromHexString(
        "2DE9F04784B004460D4617460FF2C436002D00F02181B86F002800F01D818046" +
        "28460021D7F8D0309847002800F014818146B3699847002800F00E8101786129" +
        "40F00A8141792F2940F006818179782940F00281C1792D2940F0FE80017A427A" +
        "74291ED1722A40F0F780404610F0080F00F0F28040460323184001280FD10020" +
        "0090484631466A316A46D7F8D430984728B100984BF68031884200F2DD800125" +
        "28E0642909D1742A40F0D680404610F0100F00F0D18002251CE0722940F0CC80" +
        "612A40F0C980404603231840032840F0C38000200090484631466F316A46D7F8" +
        "D4309847002800F0B7800098082840F0B3800325012C11D8032D00F0AD803046" +
        "243000210022F36898470028C0F2A48073699847012004B0BDE8F08730462430" +
        "02210022F368984781460028C0F2948000900020019040F28001C0F204010322" +
        "0123D6F810C0E04780464846736998474046401C00F080804046002800F07C80" +
        "D8F8000045F25631C3F25011884240F06C80D8F870000228C0F0678030463930" +
        "0021336898478146002800F05E80484631464231324647323B68984748463146" +
        "4C31D7F884203B68984748463146503132465D323B68984748463146603108F1" +
        "60023B6898471820D7F8DC3098478246B8B3CAF80080CAF80450CAF80C60CAF8" +
        "1090D8F85800CAF814004846D7F8E010D7F8C030984708B302907969009140F2" +
        "50110FF25C02521C5346D7F8C4C0E0470298D7F8C8309847606E10B1D7F8C830" +
        "9847C4F86490C8F81050D8F81400401CC8F81400012004B0BDE8F08750467B69" +
        "98474846D7F8C8309847404640F28001C0F20401F3699847002004B0BDE8F087" +
        "2DE9F04F93B00C461546002A00F0A0802E68EF68002E00F09B80306F002800F0" +
        "9B80B06D6969884208D06861286928B13946603106F160023B6A9847206810F0" +
        "100F1ED110F4A07F00F08280A068002800F07E80416A090A142905D10122AB68" +
        "5B1CAB60F36103E06E2940F07180022212920020804681468246401E10901190" +
        "1DE0D4F808804046002800F061804046694601227B689847002800F059800298" +
        "814603988246002800F04D80D8F828001090D8F82C0011906868000212905046" +
        "1F3020F0070BB06A316C421A02EB0B02B1688A4234D8491E06F1800402460A40" +
        "45F2453CC4F6503C44F802C0121D0A4044F802A0121D0A40109B44F80230121D" +
        "0A40119B44F80230121D0A40AB6844F80230121D0A40129B44F80230121D0023" +
        "534507D20A4019F803C004F802C05B1C521CF5E7BFF35B8F00EB0B00B06202E0" +
        "306D401C3065404610B16946BB689847012013B0BDE8F08F00202860304640F2" +
        "8001C0F20401FB699847022013B0BDE8F08F00BF");

    public sealed record SpatialCaveSymbols(
        uint FnFactoryMake,
        uint FnBufferMap,
        uint FnBufferUnmap,
        uint FnOpen,
        uint FnMmap,
        uint FnClose,
        uint FnStructGetName,
        uint FnMunmap = 0,
        uint FnSetArg = 0);

    public static uint ComputeHwSpatialFlags(DspConfig cfg, bool spatialRingReady)
    {
        if (cfg == null || !cfg.Enabled || !spatialRingReady) return 0u;
        uint modeId = cfg.HwSpatialMode switch
        {
            "v2b-atmos" or "v2b-ms12" => 1u,
            "v14-hbr" => 2u,
            "v14-pcm512" => 3u,
            _ => 0u
        };
        if (modeId == 0u) return 0u;
        uint codecMask = modeId == 1u ? 0x08u : (modeId == 2u ? 0x18u : 0x00u); // bit3=truehd, bit4=dts
        return modeId | 0x04u | codecMask; // bit2=ringReady
    }

    public static byte[] BuildSpatialCave(SpatialCaveSymbols syms)
    {
        byte[] cave = new byte[SPATIAL_CAVE_LEN];
        Array.Copy(CodeSpatialCave, 0, cave, 0, CodeSpatialCave.Length);
        int t = (int)SPATIAL_TABLE_REL;
        BitConverter.GetBytes(syms.FnFactoryMake).CopyTo(cave, t + 0x00);
        BitConverter.GetBytes(syms.FnBufferMap).CopyTo(cave, t + 0x04);
        BitConverter.GetBytes(syms.FnBufferUnmap).CopyTo(cave, t + 0x08);
        BitConverter.GetBytes(syms.FnOpen).CopyTo(cave, t + 0x0c);
        BitConverter.GetBytes(syms.FnMmap).CopyTo(cave, t + 0x10);
        BitConverter.GetBytes(syms.FnClose).CopyTo(cave, t + 0x14);
        BitConverter.GetBytes(syms.FnStructGetName).CopyTo(cave, t + 0x18);
        BitConverter.GetBytes(syms.FnMunmap).CopyTo(cave, t + 0x1c);
        BitConverter.GetBytes(syms.FnSetArg).CopyTo(cave, t + 0x20);

        Encoding.ASCII.GetBytes("/dev/shm/vab_es_ring").CopyTo(cave, t + 0x24);
        Encoding.ASCII.GetBytes("fakesink").CopyTo(cave, t + 0x39);
        Encoding.ASCII.GetBytes("sync").CopyTo(cave, t + 0x42);
        Encoding.ASCII.GetBytes("true").CopyTo(cave, t + 0x47);
        Encoding.ASCII.GetBytes("qos").CopyTo(cave, t + 0x4c);
        Encoding.ASCII.GetBytes("max-lateness").CopyTo(cave, t + 0x50);
        Encoding.ASCII.GetBytes("-1").CopyTo(cave, t + 0x5d);
        Encoding.ASCII.GetBytes("ts-offset").CopyTo(cave, t + 0x60);
        Encoding.ASCII.GetBytes("rate").CopyTo(cave, t + 0x6a);
        Encoding.ASCII.GetBytes("channels").CopyTo(cave, t + 0x6f);
        return cave;
    }

    // Tightened 76 B MmpcmCave (ChunkStub 10 B + DurStub 22 B + BpmStub 44 B):
    // Fits BOTH S90C (0xba0c..0xbdc3) AND S95H's exact 76 B zero cave (0xbd78..0xbdc3)!
    public const uint MMPCM_CHUNK_STUB_REL = 0x00u;
    public const uint MMPCM_DUR_STUB_REL   = 0x0Au;
    public const uint MMPCM_BPM_STUB_REL   = 0x20u;

    public static readonly byte[] MmpcmCave = Compat.FromHexString(
        "06EB46094FEA09297047" +
        "D5F81032DB08022B38BF022307FB03F707EE907A7047" +
        "D4F81032DB08022B38BF0223D4F8241209B94BF6803103FB01F303FB02F340F2E831B3FBF1F303B901237047");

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
                H("42F6D453E718E35623B94DE017F9643F002B49D0394628466AF7A4E90028F5D0236844F6C22203930220DFF8503C032102927B440193DFF8483CDFF8482C7B440093DFF8443C7A44059707467B4404956AF726E9"),
                H("104F7F44FB6F33B1012059463A46984708B1012713E0288846F66F5188420FD1A87878280CD15EB1304607A16AF79AE920B9D7F804311BB180F086BF022709E032E000BF36100800747275652D68640000000000")),

            // Unlock true 64 MB forward read-ahead in gstqueue2 (bypass 5 MB caller immediates & 15 MB adaptive ceiling;
            // skip 0x043754 to avoid signed int32 overflow with movt r7, #0xa980 — streaming_update_buffer_setting never shrinks)
            new("mmf_q2_5m_1",                LIB_MMF, 0x094a5e, H("4FF4A003"), H("4FF08063")),
            new("mmf_q2_5m_2",                LIB_MMF, 0x0957c8, H("4FF4A007"), H("4FF08067")),
            new("mmf_q2_5m_3",                LIB_MMF, 0x095b70, H("4FF4A007"), H("4FF08067")),
            new("mmf_q2_5m_4",                LIB_MMF, 0x0bd8e2, H("4FF4A007"), H("4FF08067")),
            new("mmf_q2_cap_2",               LIB_MMF, 0x04397c, H("4FF47003"), H("4FF08063")),
            new("mmf_q2_cap_3",               LIB_MMF, 0x0449ce, H("4FF47006"), H("4FF08066")),

            // Trampoline hooks (installed AFTER 0-xref code+HDR region is populated!)
            new("mmf_hook_3b",                LIB_MMF, 0x0c5eee, H("9DF719FF"), H("73F077FA")),
            new("mmf_hook_3a",                LIB_MMF, 0x0c5746, H("00F0DC84"), H("73F0D3BE")),
            new("mmf_hook_ini",               LIB_MMF, 0x058e8a, H("BDE8F08F"), H("E0F05FBB")),
            new("mmf_hook_track_info_cap",    LIB_MMF, 0x041e0c, H("D8F8D03D"), H("F7F0C2FB")),
            new("mmf_hook_track_cap",         LIB_MMF, 0x0e691e, H("0346206D"), H("52F02FFE")),

            // libgstmmpcmsink.so S24LE frame-alignment & dynamic bit-depth patches (6 patches; installed AFTER 76 B MmpcmCave!)
            new("mmpcm_alloc_ringbuf",        LIB_MMPCM, 0x005258, H("38BF400303D34FF4A043"), H("34BF4FF440534FF4C043")),
            new("mmpcm_write_chunk",          LIB_MMPCM, 0x005df4, H("4FEA8629"),             H("05F00AFE")),
            new("mmpcm_adj_dur_1",            LIB_MMPCM, 0x002c48, H("7F0007EE907A"),         H("08F0E5FE00BF")),
            new("mmpcm_adj_dur_2",            LIB_MMPCM, 0x002dc6, H("7F0007EE907A"),         H("08F026FE00BF")),
            new("mmpcm_bpm_1",                LIB_MMPCM, 0x005c08, H("602303FB02F3"),         H("05F010FF00BF")),
            new("mmpcm_bpm_2",                LIB_MMPCM, 0x00605e, H("03FB02F3"),             H("05F0E5FC")),
            // NOP all 4 gst_base_sink_set_max_lateness (blx #0x25c0) calls (incl. init 40 ms) so fastRenderingMs=60 pre-buffers DEC0
            // via ts-offset = -60 ms while preserving stock unlimited max-lateness = -1 (no late-frame drops on recovery)
            new("mmpcm_no_maxlat_1",          LIB_MMPCM, 0x004b30, H("FDF746ED"),             H("00BF00BF")),
            new("mmpcm_no_maxlat_init",       LIB_MMPCM, 0x00571e, H("FCF750EF"),             H("00BF00BF")),
            new("mmpcm_no_maxlat_2",          LIB_MMPCM, 0x0064be, H("FCF780E8"),             H("00BF00BF")),
            new("mmpcm_no_maxlat_3",          LIB_MMPCM, 0x007b14, H("FAF754ED"),             H("00BF00BF")),
        };
    }

    public static byte[] BuildInitRegion(byte[] initialHdr, ResolvedFirmwarePlan? fwPlan = null)
    {
        int expectedHdrLen = fwPlan != null && fwPlan.HdrLength > 0 ? fwPlan.HdrLength : HDR_LEN;
        if (initialHdr.Length != expectedHdrLen)
            throw new ArgumentException($"HDR must be {expectedHdrLen} bytes, got {initialHdr.Length}");
        byte[] c3b       = fwPlan?.Code3B?.Length > 0 ? fwPlan.Code3B : Code3B;
        byte[] cApAc3    = fwPlan?.CodeAutoplugAc3?.Length > 0 ? fwPlan.CodeAutoplugAc3 : CodeAutoplugAc3;
        byte[] c3a       = fwPlan?.Code3A?.Length > 0 ? fwPlan.Code3A : Code3A;
        byte[] cWait     = fwPlan?.CodeWaitMmpcm?.Length > 0 ? fwPlan.CodeWaitMmpcm : CodeWaitMmpcm;
        byte[] cIni      = fwPlan?.CodeIni?.Length > 0 ? fwPlan.CodeIni : CodeIni;
        byte[] cTrkCap   = fwPlan?.CodeTrackCap?.Length > 0 ? fwPlan.CodeTrackCap : CodeTrackCap;
        byte[] cTrkInfo  = fwPlan?.CodeTrackInfoCap?.Length > 0 ? fwPlan.CodeTrackInfoCap : CodeTrackInfoCap;
        byte[] cSetArg   = fwPlan?.CodeSetArgDup?.Length > 0 ? fwPlan.CodeSetArgDup : CodeSetArgDup;
        byte[] c3bHelp   = fwPlan?.Code3BHelper?.Length > 0 ? fwPlan.Code3BHelper : Code3BHelper;
        byte[] cAttach   = fwPlan?.AttachProbe?.Length > 0 ? fwPlan.AttachProbe : AttachProbe;
        byte[] cProbe    = fwPlan?.CodeProbe?.Length > 0 ? fwPlan.CodeProbe : CodeProbe;

        int regionLen = fwPlan != null && fwPlan.RegionLength > 0 ? fwPlan.RegionLength : REGION_LEN;
        int helperRel = fwPlan != null && fwPlan.Helper3BOffsetInRegion > 0 ? fwPlan.Helper3BOffsetInRegion : (int)(OFF_3B_HELPER_CODE - OFF_3B_CODE);
        int attachRel = fwPlan != null && fwPlan.AttachProbeOffsetInRegion > 0 ? fwPlan.AttachProbeOffsetInRegion : (int)(OFF_ATTACH_PROBE_CODE - OFF_3B_CODE);
        int probeRel  = fwPlan != null && fwPlan.ProbeOffsetInRegion > 0 ? fwPlan.ProbeOffsetInRegion : (int)(OFF_PROBE_CODE - OFF_3B_CODE);

        byte[] region = new byte[regionLen];
        Array.Copy(c3b,        0, region, 0,                                           c3b.Length);
        Array.Copy(cApAc3,     0, region, (int)(OFF_AUTOPLUG_AC3_CODE - OFF_3B_CODE),  cApAc3.Length);
        Array.Copy(c3a,        0, region, (int)(OFF_3A_CODE - OFF_3B_CODE),            c3a.Length);
        Array.Copy(cWait,      0, region, (int)(OFF_WAIT_MMPCM_CODE - OFF_3B_CODE),    cWait.Length);
        Array.Copy(cIni,       0, region, (int)(OFF_INI_CODE - OFF_3B_CODE),           cIni.Length);
        Array.Copy(cTrkCap,    0, region, (int)(OFF_TRACKCAP_CODE - OFF_3B_CODE),      cTrkCap.Length);
        Array.Copy(cTrkInfo,   0, region, (int)(OFF_TRACKINFOCAP_CODE - OFF_3B_CODE),  cTrkInfo.Length);
        Array.Copy(initialHdr, 0, region, (int)(OFF_HDR - OFF_3B_CODE),                expectedHdrLen);
        Array.Copy(cSetArg,    0, region, (int)(OFF_SETARGDUP_CODE - OFF_3B_CODE),     cSetArg.Length);
        Array.Copy(c3bHelp,    0, region, helperRel,                                   c3bHelp.Length);
        Array.Copy(cAttach,    0, region, attachRel,                                   cAttach.Length);
        Array.Copy(cProbe,     0, region, probeRel,                                    cProbe.Length);
        return region;
    }

    public static bool ComputeForceSwAc3(DspConfig cfg, AudioOutputState output)
    {
        if (!cfg.Enabled || !cfg.Ac3DialogBoost || !output.Ok) return false;
        if (cfg.SoundMode == "original") return false;
        if (output.IsEffectivePassThrough) return false;
        if (output.IsStandaloneTvSpeakers) return true;
        string summary = output.Summary();
        // Wired eARC Q-Symphony (excluding Soundframe 17, which avocd downgrades to ARC_PCM 2.0) gets parity with plain eARC
        // when the user opts out of bit-exact; optical-symphony, wifi-symphony, and ARC-only stay excluded to preserve 5.1 DD.
        if ((summary == "earc" ||
             (summary == "symphony" && output.EarcOn && output.SpeakerSelection != 17)) &&
            cfg.EarcDspMode != "bit-exact")
            return true;
        return false;
    }

    // Option B (opt-in): strictly standalone TV speakers ONLY (and never in Original mode) — NEVER engaged on eARC/ARC/Optical/Pass-Through/BT!
    public static bool ComputeForceSwEac3(DspConfig cfg, AudioOutputState output)
    {
        if (!cfg.Enabled || !cfg.Eac3DialogBoost || !output.Ok) return false;
        if (cfg.SoundMode == "original") return false;
        if (output.IsEffectivePassThrough) return false;
        return output.IsStandaloneTvSpeakers;
    }

    public static EffectiveDspPlan ComputeEffectiveDsp(DspConfig cfg, AudioOutputState output)
    {
        cfg.Clamp();
        string outMode = cfg.OutputMode;
        if (!cfg.Enabled)
            return new EffectiveDspPlan(false, 0.0, 0.0, false, "auto-mch", "disabled", false, false);

        bool forceSwAc3 = ComputeForceSwAc3(cfg, output);
        bool forceSwEac3 = ComputeForceSwEac3(cfg, output);

        // Original (Music) mode: keep Layer 0A active (DTS/TrueHD/FLAC continue playing in 24-bit bypass),
        // while keeping AC-3/E-AC-3 on 100% stock HW OMX (full loudness & native Dolby Atmos JOC).
        if (cfg.SoundMode == "original")
            return new EffectiveDspPlan(false, 0.0, 0.0, false, outMode, "original-bypass", false, false);

        // Fail-safe: when output detection has never succeeded (output.Ok == false),
        // treat as external so an eARC AVR never gets unexpected TV parity gain.
        bool isUnknown = !output.Ok;
        bool isExternal = !output.IsStandaloneTvSpeakers;
        double baseGainDb = isExternal ? 0.0 : cfg.TvParityGainDb;
        double dialogDb = cfg.EffectiveSwDialogBoostDb();
        bool limiter = cfg.LimiterEnabled;

        // When DNSE 3D sound is active on Standard SM=1 (Cinema 3D Surround), 3D=on lifts SW 5.1/7.1 by +3 dB;
        // apply automatic -3 dB parity compensation so loudness matches cleanly without clipping.
        // Spatial Cinema (spatial-ai / spatial-smooth) and Cinema Loud (amplify-3d) keep full tvParityGainDb (+6 dB).
        // Note: Samsung bypasses DNSE 3D on 2.0 stereo output, so do NOT apply -3 dB compensation in stereo-downmix mode!
        bool cinema3dComp = !isExternal &&
            !string.Equals(outMode, "stereo-downmix", StringComparison.Ordinal) &&
            cfg.SoundMode == "cinema" &&
            cfg.CinemaStyle == "3d-surround" &&
            TvDspGuard.ParseMode(cfg.TvDspGuardMode) != TvDspGuardMode.Off;
        if (cinema3dComp)
        {
            baseGainDb = Math.Max(0.0, baseGainDb - 3.0);
        }

        if (isExternal)
        {
            if (output.IsEffectivePassThrough)
                return new EffectiveDspPlan(false, 0.0, 0.0, false, outMode,
                    output.IsQsymphonyOutput ? "symphony-passthrough-bypass" : "earc-passthrough-bypass", forceSwAc3, forceSwEac3);
            if (cfg.EarcDspMode == "bit-exact")
                return new EffectiveDspPlan(false, 0.0, 0.0, false, outMode,
                    isUnknown ? "unknown-output-bit-exact"
                        : (output.IsQsymphonyOutput ? $"{output.Summary()}-bit-exact"
                            : (output.EarcOn ? "earc-bit-exact" : "external-bit-exact")),
                    forceSwAc3, forceSwEac3);
            // TvParityGainDb is exclusively for SW mmpcmsink on standalone TV speakers — never external outputs
            baseGainDb = 0.0;
        }

        // Preserve bit-exact S24LE fast path when DSP is effectively identity (0 dB gain, 0 dB dialog, limiter off)
        bool needsDsp = baseGainDb > 0.05 || dialogDb > 0.05 || limiter;
        if (!needsDsp)
            return new EffectiveDspPlan(false, 0.0, 0.0, false, outMode, "identity-bit-exact", forceSwAc3, forceSwEac3);

        string reason = isExternal
            ? (output.IsQsymphonyOutput ? $"{output.Summary()}-{cfg.EarcDspMode}" : $"external-{cfg.EarcDspMode}")
            : cfg.SoundMode switch
            {
                "night" => cfg.NightStyle switch
                {
                    "gentle" => "tv-speakers-night-gentle-dsp",
                    "spatial" => "tv-speakers-night-spatial-dsp",
                    _ => "tv-speakers-night-dsp"
                },
                "dialog" => "tv-speakers-dialog-dsp",
                _ => cfg.CinemaStyle switch
                {
                    "spatial-ai" => "tv-speakers-cinema-spatial",
                    "spatial-smooth" => "tv-speakers-cinema-spatial-smooth",
                    "3d-surround" => "tv-speakers-cinema-3d",
                    "amplify-3d" => "tv-speakers-cinema-amplify-3d",
                    "pure" => "tv-speakers-cinema-pure",
                    _ => "tv-speakers-cinema-dsp"
                }
            };
        return new EffectiveDspPlan(true, baseGainDb, dialogDb, limiter, outMode, reason, forceSwAc3, forceSwEac3);
    }

    // Compact bit-exact float serializer for GStreamer 1.22 audioconvert mix-matrix (verified bit-identical SHA-256
    // to "(float)X.XXXX" on Samsung Tizen 9 GStreamer 1.22; saves >140 B so 3/4/5/6/8ch matrices all fit inside single-page HDR).
    private static string FmtMx(float v) =>
        Math.Abs(v - 1.0f) < 1e-6f ? "1" :
        (Math.Abs(v) < 1e-6f ? "0" : string.Format(CultureInfo.InvariantCulture, "{0:F4}", v));

    public static string BuildMixMatrix(int channels, double dialogBoostDb)
    {
        if (channels != 3 && channels != 4 && channels != 5 && channels != 6 && channels != 8)
            throw new ArgumentOutOfRangeException(nameof(channels), "mix-matrix only supported for 3, 4, 5, 6, or 8 channels");
        double d = Math.Clamp(dialogBoostDb, 0.0, 9.0);
        // GStreamer audioconvert enforces strict [-1.0, 1.0]: set FC=1.0, other=10^(-D/20),
        // then compensate downstream volume by *10^(+D/20) for bit-equivalent +D dB on FC!
        float otherGain = (float)Math.Pow(10.0, -d / 20.0);
        if (otherGain > 1.0f) otherGain = 1.0f;

        if (channels == 3)
        {
            // 6x3 matrix: pads 3.0 (FL, FR, FC) -> 5.1 (FL, FR, FC, LFE=0, SL=0, SR=0)
            // Fixes -80 dB silent FC on mmpcmsink/GStreamer default <> upmixer AND enables discrete FC dialog boost!
            var rows3 = new List<string>(6);
            for (int r = 0; r < 6; r++)
            {
                var cols3 = new List<string>(3);
                for (int c = 0; c < 3; c++)
                {
                    if (r < 3 && c == r)
                        cols3.Add(FmtMx(r == 2 ? 1.0f : otherGain));
                    else
                        cols3.Add("0");
                }
                rows3.Add("<" + string.Join(",", cols3) + ">");
            }
            return "<" + string.Join(",", rows3) + ">";
        }

        if (channels == 4)
        {
            // 6x4 matrix: pads 4.0 quad (FL, FR, SL, SR) -> 5.1 (FL, FR, FC=0, LFE=0, SL, SR) at exact unity
            // Fixes -12 dB surround attenuation on GStreamer default <> upmixer!
            var rows4 = new List<string>(6);
            for (int r = 0; r < 6; r++)
            {
                var cols4 = new List<string>(4);
                for (int c = 0; c < 4; c++)
                {
                    bool match = (r < 2 && c == r) || (r >= 4 && c == r - 2);
                    cols4.Add(match ? "1" : "0");
                }
                rows4.Add("<" + string.Join(",", cols4) + ">");
            }
            return "<" + string.Join(",", rows4) + ">";
        }

        if (channels == 5)
        {
            // 6x5 matrix: pads 5.0 (FL, FR, FC, SL/RL, SR/RR) -> 5.1 (FL, FR, FC, LFE=0, SL, SR)
            // so mmpcmsink receives standard 6ch PCM without silent FC/SL/SR, with full discrete FC boost!
            var rows5 = new List<string>(6);
            for (int r = 0; r < 6; r++)
            {
                var cols5 = new List<string>(5);
                for (int c = 0; c < 5; c++)
                {
                    bool match = (r < 3 && c == r) || (r >= 4 && c == r - 1);
                    if (match)
                        cols5.Add(FmtMx(r == 2 ? 1.0f : otherGain));
                    else
                        cols5.Add("0");
                }
                rows5.Add("<" + string.Join(",", cols5) + ">");
            }
            return "<" + string.Join(",", rows5) + ">";
        }

        var rows = new List<string>(channels);
        for (int r = 0; r < channels; r++)
        {
            var cols = new List<string>(channels);
            for (int c = 0; c < channels; c++)
            {
                if (r == c)
                    cols.Add(FmtMx(r == 2 ? 1.0f : otherGain)); // channel 2 = Front Center (FC) in 5.1 & 7.1
                else
                    cols.Add("0");
            }
            rows.Add("<" + string.Join(",", cols) + ">");
        }
        return "<" + string.Join(",", rows) + ">";
    }

    public static string BuildDownmixMatrix(int channels, double dialogBoostDb)
    {
        if (channels != 3 && channels != 4 && channels != 5 && channels != 6 && channels != 8)
            throw new ArgumentOutOfRangeException(nameof(channels), "downmix matrix only supported for 3, 4, 5, 6, or 8 channels");
        double d = Math.Clamp(dialogBoostDb, 0.0, 9.0);
        const double invSqrt2 = 0.7071067811865475;
        bool hasCenter = channels != 4;
        double fcBoost = hasCenter ? Math.Pow(10.0, d / 20.0) : 0.0;
        int surPairs = channels == 8 ? 2 : (channels == 3 ? 0 : 1); // 3.0: 0; 4.0/5.0/5.1: 1; 7.1: 2
        double norm = (1.0 + (hasCenter ? invSqrt2 * fcBoost : 0.0) + surPairs * invSqrt2) * 1.0002; // 1.0002 guard ensures F4-rounded row sum <= 1.0000

        float gFront  = (float)(1.0 / norm);
        float gCenter = (float)((invSqrt2 * fcBoost) / norm);
        float gSur    = (float)(invSqrt2 / norm);

        var rowL = new List<string>(channels);
        var rowR = new List<string>(channels);
        for (int c = 0; c < channels; c++)
        {
            if (c == 0) { rowL.Add(FmtMx(gFront));  rowR.Add("0"); }
            else if (c == 1) { rowL.Add("0"); rowR.Add(FmtMx(gFront)); }
            else if (channels == 4)
            {
                if (c == 2) { rowL.Add(FmtMx(gSur)); rowR.Add("0"); }  // SL/RL (2)
                else { rowL.Add("0"); rowR.Add(FmtMx(gSur)); }         // SR/RR (3)
            }
            else if (c == 2) { rowL.Add(FmtMx(gCenter)); rowR.Add(FmtMx(gCenter)); }
            else if (channels == 5)
            {
                if (c == 3) { rowL.Add(FmtMx(gSur)); rowR.Add("0"); }  // SL/RL (3)
                else { rowL.Add("0"); rowR.Add(FmtMx(gSur)); }         // SR/RR (4)
            }
            else if (c == 3) { rowL.Add("0"); rowR.Add("0"); } // LFE omitted in standard Lo/Ro downmix
            else if (c % 2 == 0) { rowL.Add(FmtMx(gSur)); rowR.Add("0"); } // RL (4), SL (6)
            else { rowL.Add("0"); rowR.Add(FmtMx(gSur)); }                 // RR (5), SR (7)
        }
        return "<<" + string.Join(",", rowL) + ">,<" + string.Join(",", rowR) + ">>";
    }

    private static bool? _hasAudioBufferSplitCached;
    public static bool HasAudioBufferSplitPlugin()
    {
        if (_hasAudioBufferSplitCached.HasValue) return _hasAudioBufferSplitCached.Value;
        bool found = Compat.IsLinux() && (
            File.Exists("/usr/lib/gstreamer-1.0/libgstaudiobuffersplit.so") ||
            File.Exists("/lib/gstreamer-1.0/libgstaudiobuffersplit.so") ||
            File.Exists("/usr/lib64/gstreamer-1.0/libgstaudiobuffersplit.so"));
        _hasAudioBufferSplitCached = found;
        return found;
    }

    public static byte[] BuildHdr(
        uint mmfBase,
        uint hdrMuseAddr,
        MuseSymbols syms,
        DspConfig cfg,
        EffectiveDspPlan plan,
        bool mmpcmReady = true,
        uint hdrSeq = 2u,
        bool swChCellAvailable = true,
        bool audioBufferSplitAvailable = true,
        DeviceCapabilities? deviceCaps = null,
        ResolvedFirmwarePlan? fwPlan = null,
        uint? swChRuntimeAddr = null,
        bool spatialRingReady = false,
        uint spatialAttachFnAddr = 0u,
        uint spatialTapFnAddr = 0u)
    {
        cfg.Clamp();
        int hdrLen = fwPlan != null && fwPlan.HdrLength > 0 ? fwPlan.HdrLength : HDR_LEN;
        int createTableOff = fwPlan != null && fwPlan.HdrCreateTableOff > 0 ? fwPlan.HdrCreateTableOff : HDR_CREATE_TABLE_OFF;
        bool compactStrings = hdrLen < HDR_LEN;
        byte[] buf = new byte[hdrLen];
        using var ms = new MemoryStream(buf);
        using var bw = new BinaryWriter(ms);

        // StringPool starts at +0x120 (immediately after 96-byte Live Probe & Extended Table @ +0xc0..+0x11f)
        // and ends strictly before CreateTable @ createTableOff (+0x4e0 standard / +0x464 compact).
        // Add ALL fixed/constant strings FIRST in deterministic order so CreateTable & PropTable string addresses
        // remain 100% immutable across UpdateLiveHdr calls!
        int strCursor = 0x120;
        var strCache = new Dictionary<string, uint>(StringComparer.Ordinal);
        uint AddStr(string s)
        {
            if (strCache.TryGetValue(s, out uint existing)) return existing;
            uint addr = hdrMuseAddr + (uint)strCursor;
            byte[] bytes = Encoding.ASCII.GetBytes(s);
            if (strCursor + bytes.Length + 1 > createTableOff)
                throw new InvalidOperationException($"HDR StringPool overflow at {strCursor} + {bytes.Length + 1} > {createTableOff}");
            Array.Copy(bytes, 0, buf, strCursor, bytes.Length);
            buf[strCursor + bytes.Length] = 0;
            strCursor += bytes.Length + 1;
            strCache[s] = addr;
            return addr;
        }

        bool isStereoDownmix = string.Equals(plan.OutputMode, "stereo-downmix", StringComparison.Ordinal);
        bool runCode3B = cfg.Enabled;

        uint mixMatrixPropPtr;
        uint volumePropPtr;
        uint capsPropPtr;
        uint enabledPropPtr;
        uint truePtr;
        uint falsePtr;
        uint ditheringPropPtr;
        uint zeroStrPtr;
        uint sinkStrPtr;
        uint channelsStrPtr;
        uint emptyMxPtr;
        uint frPropPtr;
        uint capsS24Ptr;
        uint capsF32AutoPtr;
        uint slot9CapsPtr;
        uint slot9Pad6CapsPtr;
        uint volBasePtr;
        (uint slot, uint factoryPtr, uint namePtr)[] creates;

        if (!compactStrings)
        {
            // Standard 1,312 B HDR layout (byte-for-byte identical to baseline)
            mixMatrixPropPtr = AddStr("mix-matrix");
            volumePropPtr    = AddStr("volume");
            capsPropPtr      = AddStr("caps");
            enabledPropPtr   = AddStr("enabled");
            truePtr          = AddStr("true");
            falsePtr         = AddStr("false");
            ditheringPropPtr = AddStr("dithering");
            zeroStrPtr       = AddStr("0");
            sinkStrPtr       = AddStr("sink");
            channelsStrPtr   = AddStr("channels");
            emptyMxPtr       = AddStr("<>");
            frPropPtr        = AddStr("fast-rendering");
            capsS24Ptr       = AddStr("audio/x-raw,format=S24LE,layout=interleaved");
            capsF32AutoPtr   = AddStr("audio/x-raw,format=F32LE,layout=interleaved");
            uint capsF32DownPtr = AddStr("audio/x-raw,format=F32LE,layout=interleaved,channels=2");
            uint capsF32Ch6Ptr  = AddStr("audio/x-raw,format=F32LE,layout=interleaved,channels=6");

            // Pre-populate CreateTable factory/name strings so their addresses never move
            uint facSplitPtr = AddStr("audiobuffersplit");
            uint nmSplitPtr  = AddStr("vab-split");
            uint nmVolPtr    = AddStr("vab-vol");
            uint facLimPtr   = AddStr("rglimiter");
            uint nmLimPtr    = AddStr("vab-lim");
            uint facConvPtr  = AddStr("audioconvert");
            uint nmConvPtr   = AddStr("vab-conv2");
            uint facCapsPtr  = AddStr("capsfilter");
            uint nmCapsPtr   = AddStr("vab-caps-s24");

            creates = !runCode3B
                ? Array.Empty<(uint slot, uint factoryPtr, uint namePtr)>()
                : audioBufferSplitAvailable
                    ? new (uint slot, uint factoryPtr, uint namePtr)[]
                    {
                        (7,  facSplitPtr,   nmSplitPtr),
                        (8,  volumePropPtr, nmVolPtr),
                        (17, facLimPtr,     nmLimPtr),
                        (15, facConvPtr,    nmConvPtr),
                        (16, facCapsPtr,    nmCapsPtr),
                    }
                    : new (uint slot, uint factoryPtr, uint namePtr)[]
                    {
                        (8,  volumePropPtr, nmVolPtr),
                        (17, facLimPtr,     nmLimPtr),
                        (15, facConvPtr,    nmConvPtr),
                        (16, facCapsPtr,    nmCapsPtr),
                    };

            slot9CapsPtr     = isStereoDownmix ? capsF32DownPtr : capsF32AutoPtr;
            slot9Pad6CapsPtr = isStereoDownmix ? capsF32DownPtr : capsF32Ch6Ptr;
            // Bug Fix #1: volBasePtr (HDR+0x2c, used for SW 1.0/2.0 streams) MUST ALWAYS be 0 dB unity ("1.000000")
            // so stereo/mono SW streams NEVER get slammed with +6 dB MCH TV parity gain!
            volBasePtr       = AddStr("1.000000");
        }
        else
        {
            // Self-contained 1,184 B Compact HDR layout (zero external pointers; reuses inline HDR gaps & C-string tails):
            //   - HDR+0x4d: "sink\0" (tail of "mmpcmsink\0" @ +0x48..+0x51)
            //   - HDR+0x52: "0\0"    (unused 2 B pad in 12 B sinkName @ +0x48..+0x53)
            //   - HDR+0x75: "<>\0"   (unused 3 B pad after "8/375\0" @ +0x6f..+0x74)
            sinkStrPtr       = hdrMuseAddr + 0x4du;
            zeroStrPtr       = hdrMuseAddr + 0x52u;
            emptyMxPtr       = hdrMuseAddr + 0x75u;

            mixMatrixPropPtr = AddStr("mix-matrix");   // +9 -> "x\0"
            volumePropPtr    = AddStr("volume");       // +5 -> "e\0"
            capsPropPtr      = AddStr("caps");
            enabledPropPtr   = AddStr("enabled");      // +6 -> "d\0"
            truePtr          = AddStr("true");
            falsePtr         = AddStr("false");
            ditheringPropPtr = AddStr("dithering");    // +8 -> "g\0"
            channelsStrPtr   = AddStr("channels");
            frPropPtr        = AddStr("fast-rendering");
            capsS24Ptr       = AddStr("audio/x-raw,format=S24LE,layout=interleaved");
            capsF32AutoPtr   = AddStr("audio/x-raw,format=F32LE,layout=interleaved");
            uint facSplitPtr = AddStr("audiobuffersplit");
            uint facLimPtr   = AddStr("rglimiter");    // +8 -> "r\0"
            uint facConvPtr  = AddStr("audioconvert");
            uint facCapsPtr  = AddStr("capsfilter");
            volBasePtr       = AddStr("1");            // exact IEEE-754 1.0 unity for SW 1.0/2.0

            creates = !runCode3B
                ? Array.Empty<(uint slot, uint factoryPtr, uint namePtr)>()
                : audioBufferSplitAvailable
                    ? new (uint slot, uint factoryPtr, uint namePtr)[]
                    {
                        (7,  facSplitPtr,   mixMatrixPropPtr + 9u),
                        (8,  volumePropPtr, volumePropPtr + 5u),
                        (17, facLimPtr,     facLimPtr + 8u),
                        (15, facConvPtr,    ditheringPropPtr + 8u),
                        (16, facCapsPtr,    enabledPropPtr + 6u),
                    }
                    : new (uint slot, uint factoryPtr, uint namePtr)[]
                    {
                        (8,  volumePropPtr, volumePropPtr + 5u),
                        (17, facLimPtr,     facLimPtr + 8u),
                        (15, facConvPtr,    ditheringPropPtr + 8u),
                        (16, facCapsPtr,    enabledPropPtr + 6u),
                    };

            if (isStereoDownmix)
            {
                uint capsF32DownPtr = AddStr("audio/x-raw,format=F32LE,layout=interleaved,channels=2");
                slot9CapsPtr     = capsF32DownPtr;
                slot9Pad6CapsPtr = capsF32DownPtr;
            }
            else
            {
                uint capsF32Ch6Ptr = AddStr("audio/x-raw,format=F32LE,layout=interleaved,channels=6");
                slot9CapsPtr     = capsF32AutoPtr;
                slot9Pad6CapsPtr = capsF32Ch6Ptr;
            }
        }

        bool limActive = plan.EnableDsp && plan.LimiterEnabled && (plan.BaseGainDb > 0.05 || plan.DialogBoostDb > 0.05);
        uint limValPtr = limActive ? truePtr : falsePtr;

        // [M3]: Fixed inline strings in reclaimed 48 B HDR+0x58..+0x87 gap (0 B taken from StringPool!):
        //   +0x58..+0x6e (23 B): "output-buffer-duration\0"
        //   +0x6f..+0x74 ( 6 B): "8/375\0" (21.333 ms = exact 1024 frames @ 48 kHz / 2048 @ 96 kHz / 4096 @ 192 kHz, zero VLA wrap!)
        //   +0x84..+0x87 ( 4 B): falsePtr (for [M2] channel-aware rglimiter=false on 1.0/2.0 streams)
        uint outBufDurPropPtr = hdrMuseAddr + 0x58u;
        uint outBufDurValPtr  = hdrMuseAddr + 0x6fu;

        var staticProps = new List<(uint slot, uint propPtr, uint valPtr)>(4);
        if (runCode3B)
        {
            staticProps.Add((9,  capsPropPtr,      slot9CapsPtr));
            staticProps.Add((15, ditheringPropPtr, zeroStrPtr));
            staticProps.Add((16, capsPropPtr,      capsS24Ptr));
            if (audioBufferSplitAvailable)
                staticProps.Add((7, outBufDurPropPtr, outBufDurValPtr));
        }

        // Variable strings follow fixed strings in single-page HDR StringPool
        uint mx3Ptr = emptyMxPtr;
        uint mx4Ptr = emptyMxPtr;
        uint mx5Ptr = emptyMxPtr;
        uint mx6Ptr = emptyMxPtr;
        uint mx8Ptr = emptyMxPtr;
        uint volMchParityPtr;
        uint volDialogPtr;

        if (plan.EnableDsp)
        {
            double baseLinear = Math.Clamp(Math.Pow(10.0, plan.BaseGainDb / 20.0), 0.0, 10.0);

            if (isStereoDownmix)
            {
                mx3Ptr = AddStr(BuildDownmixMatrix(3, plan.DialogBoostDb));
                mx4Ptr = AddStr(BuildDownmixMatrix(4, 0.0));
                mx5Ptr = AddStr(BuildDownmixMatrix(5, plan.DialogBoostDb));
                mx6Ptr = AddStr(BuildDownmixMatrix(6, plan.DialogBoostDb));
                mx8Ptr = AddStr(BuildDownmixMatrix(8, plan.DialogBoostDb));
                // Clean channel-aware parity: +8 dB MCH downmix when TV parity is active, safe under -6.02 dBFS rglimiter
                double mchParityDb = plan.BaseGainDb > 0.05 ? (plan.BaseGainDb + 2.0) : 0.0;
                double mchParityLinear = Math.Clamp(Math.Pow(10.0, mchParityDb / 20.0), 0.0, 10.0);
                volMchParityPtr = AddStr(mchParityLinear.ToString("F6", CultureInfo.InvariantCulture));
                const double invSqrt2 = 0.7071067811865475;
                double normRatio = plan.DialogBoostDb > 0.05
                    ? (1.0 + invSqrt2 * Math.Pow(10.0, plan.DialogBoostDb / 20.0) + invSqrt2) / (1.0 + 2.0 * invSqrt2)
                    : 1.0;
                double dialogLinear = Math.Clamp(mchParityLinear * normRatio, 0.0, 10.0);
                volDialogPtr = AddStr(dialogLinear.ToString("F6", CultureInfo.InvariantCulture));
            }
            else
            {
                volMchParityPtr = AddStr(baseLinear.ToString("F6", CultureInfo.InvariantCulture));
                mx4Ptr = AddStr(BuildMixMatrix(4, 0.0));
                if (plan.DialogBoostDb > 0.05)
                {
                    mx3Ptr = AddStr(BuildMixMatrix(3, plan.DialogBoostDb));
                    mx5Ptr = AddStr(BuildMixMatrix(5, plan.DialogBoostDb));
                    mx6Ptr = AddStr(BuildMixMatrix(6, plan.DialogBoostDb));
                    mx8Ptr = AddStr(BuildMixMatrix(8, plan.DialogBoostDb));
                    double dialogLinear = Math.Clamp(Math.Pow(10.0, (plan.BaseGainDb + plan.DialogBoostDb) / 20.0), 0.0, 10.0);
                    volDialogPtr = AddStr(dialogLinear.ToString("F6", CultureInfo.InvariantCulture));
                }
                else
                {
                    // Always use explicit 6x3 / 6x4 / 6x5 zero-LFE pads even when DialogBoostDb == 0:
                    // GStreamer's default mix-matrix "<>" mutes 3.0 FC (-80 dB), attenuates 4.0 surrounds (-12 dB),
                    // and dumps 5.0 into LFE!
                    mx3Ptr = AddStr(BuildMixMatrix(3, 0.0));
                    mx5Ptr = AddStr(BuildMixMatrix(5, 0.0));
                    volDialogPtr = volMchParityPtr;
                }
            }
        }
        else
        {
            // Bit-Exact 24-bit identity (or Bit-Exact Stereo 2.0 Downmix)
            volMchParityPtr = volBasePtr;
            volDialogPtr = volBasePtr;
            if (isStereoDownmix)
            {
                mx3Ptr = AddStr(BuildDownmixMatrix(3, 0.0));
                mx4Ptr = AddStr(BuildDownmixMatrix(4, 0.0));
                mx5Ptr = AddStr(BuildDownmixMatrix(5, 0.0));
                mx6Ptr = AddStr(BuildDownmixMatrix(6, 0.0));
                mx8Ptr = AddStr(BuildDownmixMatrix(8, 0.0));
            }
            else
            {
                // Bit-exact 1.0 6x3 / 6x4 / 6x5 zero-LFE pads even in Original (Music) bypass
                mx3Ptr = AddStr(BuildMixMatrix(3, 0.0));
                mx4Ptr = AddStr(BuildMixMatrix(4, 0.0));
                mx5Ptr = AddStr(BuildMixMatrix(5, 0.0));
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
        bw.Write(volBasePtr);                       // +0x2c (always "1.000000" for SW 1.0/2.0!)
        bw.Write(mixMatrixPropPtr);                 // +0x30
        bw.Write(volumePropPtr);                    // +0x34

        // INI in-RAM override fields @ +0x38..+0x53 (eliminates /hal/etc/multimedia/mmfw_player.ini bind mount!)
        bw.Write(1u); // +0x38 enableIniOverride = 1 (always route pcmaudiosink -> mmpcmsink while active)
        uint safeRingBytes = cfg.VodBufferTuning
            ? (deviceCaps != null ? (uint)deviceCaps.ComputeSafeRingBufferBytes((int)cfg.HttpMaxRingBufferBytes) : cfg.HttpMaxRingBufferBytes)
            : 0u;
        bw.Write(safeRingBytes); // +0x3c
        ulong bufTimeBits = cfg.VodBufferTuning
            ? (ulong)BitConverter.DoubleToInt64Bits(cfg.HttpBufferingTimeSec * 1000.0)
            : 0UL;
        bw.Write((uint)(bufTimeBits & 0xffffffffUL)); // +0x40 httpBufTimeLo
        bw.Write((uint)(bufTimeBits >> 32));          // +0x44 httpBufTimeHi

        byte[] sinkName = new byte[12];
        Encoding.ASCII.GetBytes("mmpcmsink").CopyTo(sinkName, 0);
        if (compactStrings) sinkName[10] = (byte)'0'; // +0x52..+0x53 = "0\0"
        bw.Write(sinkName); // +0x48..+0x53 ("mmpcmsink\0\0\0" standard / "mmpcmsink\00\0" compact)
        bw.Write(mmpcmReady ? 1u : 0u); // +0x54..+0x57 mmpcmReady handshake flag

        // Reclaimed 48 B gap @ +0x58..+0x87 ([M6]/[M3]/[M2] + HW Spatial flags/fnptrs @ +0x78..+0x83, 0 B taken from StringPool!)
        Encoding.ASCII.GetBytes("output-buffer-duration").CopyTo(buf, 0x58); // +0x58..+0x6e (23 B incl. NUL)
        Encoding.ASCII.GetBytes("8/375").CopyTo(buf, 0x6f);                  // +0x6f..+0x74 ( 6 B incl. NUL)
        if (compactStrings)
        {
            buf[0x75] = (byte)'<';
            buf[0x76] = (byte)'>';
            buf[0x77] = 0; // +0x75..+0x77 = "<>\0"
        }
        ms.Position = 0x78;
        uint hwSpFlags = ComputeHwSpatialFlags(cfg, spatialRingReady);
        bw.Write(hwSpFlags);                                           // +0x78..+0x7b hwSpatialFlags (0 when off/fail-closed)
        bw.Write(hwSpFlags != 0u ? spatialAttachFnAddr : 0u);          // +0x7c..+0x7f CodeSpatialAttach|1 (0 when off/fail-closed -> 0-overhead no-op!)
        bw.Write(hwSpFlags != 0u ? spatialTapFnAddr : 0u);             // +0x80..+0x83 CodeSpatialTap|1
        bw.Write(falsePtr); // +0x84..+0x87 falsePtr ("false" for [M2] 1.0/2.0 rglimiter disable)

        // CreateTable @ createTableOff (+0x4e0 standard / +0x464 compact; up to 5 * 12 B = 60 B)
        if (creates.Length > HDR_CREATE_TABLE_MAX)
            throw new InvalidOperationException($"HDR CreateTable overflow: {creates.Length} > {HDR_CREATE_TABLE_MAX}");
        ms.Position = createTableOff;
        foreach (var c in creates)
        {
            bw.Write(c.slot);
            bw.Write(c.factoryPtr);
            bw.Write(c.namePtr);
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

        // Live Probe & Extended Table @ +0xc0..+0x117 (22 * 4 B = 88 B)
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
        uint probeRelFrom3B = fwPlan != null && fwPlan.ProbeOffsetInRegion > 0
            ? (uint)fwPlan.ProbeOffsetInRegion
            : SemanticPatcher.REL_PROBE_CODE;
        uint probeMuseAddr = fwPlan != null
            ? (hdrMuseAddr - SemanticPatcher.REL_HDR + probeRelFrom3B)
            : (mmfBase + OFF_PROBE_CODE);
        uint swChAddr = swChRuntimeAddr ?? (mmfBase + (fwPlan != null ? fwPlan.SwChannelsVaddr : OFF_SW_CHANNELS_RW));
        bw.Write(probeMuseAddr | 1u);               // +0xfc probeFnAddr (Thumb bit 0 set!)
        bw.Write(emptyMxPtr);                       // +0x100 emptyMxPtr ("<>")
        uint forceSwMask = (plan.ForceSwAc3 ? 1u : 0u) | (plan.ForceSwEac3 ? 2u : 0u);
        bw.Write(forceSwMask);                      // +0x104 forceSwMask (bit0=AC3, bit1=EAC3)
        bw.Write(swChCellAvailable ? swChAddr : 0u); // +0x108 swChPtr (writable rw-p 4-byte cell!)
        bw.Write(mx5Ptr);                           // +0x10c mx5Ptr (6x5 5.0->5.1 or 2x5 downmix)
        bw.Write(volMchParityPtr);                  // +0x110 volMchParityPtr (base parity for 4.0 quad without FC attenuation)
        bw.Write(slot9Pad6CapsPtr);                 // +0x114 slot9Pad6CapsPtr (channels=6 for 3/4/5ch auto-mch, channels=2 for downmix)
        bw.Write(mx3Ptr);                           // +0x118 mx3Ptr (6x3 3.0->5.1 with discrete FC boost, or 2x3 downmix)
        bw.Write(mx4Ptr);                           // +0x11c mx4Ptr (6x4 4.0->5.1 unity quad pad, or 2x4 downmix)

        return buf;
    }

    private static byte[] H(string hex) => Compat.FromHexString(hex);
}

public static class BreakthroughB
{
    // #61: Exact GST_PAD_PROBE_TYPE_BUFFER (0x10) | GST_PAD_PROBE_TYPE_EVENT_DOWNSTREAM (0x40)
    // Never pass 0x04 (DATA_DOWNSTREAM), which expands to 0x6f0 on S90C and fires on GstQuery*/GstBufferList*.
    public const uint GST_PAD_PROBE_TYPE_EXACT = 0x50u;
    public const uint GST_PAD_PROBE_REMOVE = 2u;
    public const uint GST_PAD_PROBE_OK = 1u;
    public const int TEARDOWN_DRAIN_MS = 220; // >= 200 ms (> CodeWaitMmpcm 150 ms g_usleep)

    // #60: 21/21 public libgstreamer-1.0.so.0 exports
    public static readonly string[] RequiredGStreamerExports =
    {
        "gst_mini_object_make_writable",
        "gst_buffer_map",
        "gst_buffer_unmap",
        "gst_bin_add",
        "gst_pad_get_peer",
        "gst_element_get_static_pad",
        "gst_pad_add_probe",
        "gst_pad_remove_probe",
        "gst_structure_get_value",
        "gst_value_get_bitmask",
        "gst_event_parse_caps",
        "gst_caps_get_structure",
        "gst_structure_get_int",
        "gst_util_set_object_arg",
        "gst_element_factory_make",
        "gst_element_link_many",
        "gst_pad_unlink",
        "gst_pad_link",
        "gst_element_sync_state_with_parent",
        "gst_object_unref",
        "gst_mini_object_unref"
    };

    // #60: 4/4 public libglib-2.0.so.0 exports
    public static readonly string[] RequiredGLibExports =
    {
        "g_strdup",
        "g_free",
        "g_usleep",
        "g_malloc0"
    };

    // #65, #70: Mono 1.0 (channels < 3) ALWAYS forces fcIndex = -1 (0-copy unity 0 dB fast-path).
    // For channels >= 3, compute exact FC index from channel-mask bit 2 (0x4) + popcount(mask & 0x3).
    public static int ComputeFcIndex(int channels, ulong channelMask)
    {
        if (channels < 3) return -1;
        if ((channelMask & 0x4UL) == 0) return -1;
        int idx = 0;
        if ((channelMask & 0x1UL) != 0) idx++;
        if ((channelMask & 0x2UL) != 0) idx++;
        return idx < channels ? idx : -1;
    }

    public static bool HasDiscreteCenter(int channels, ulong channelMask)
    {
        return ComputeFcIndex(channels, channelMask) >= 0;
    }

    // #70: (float)-typed GStreamer mix-matrix for 2.1, 3.0, 3.1, 4.0, 5.0, 5.1, 6.1, 7.1 + Stereo Downmix
    public static string BuildFloatTypedMixMatrix(int channels, ulong channelMask, bool stereoDownmix, double baseGainDb, double dialogBoostDb)
    {
        if (channels <= 2) return "<>";
        double baseLin = Math.Pow(10.0, baseGainDb / 20.0);
        int fcIdx = ComputeFcIndex(channels, channelMask);
        double fcLin = fcIdx >= 0 ? Math.Pow(10.0, (baseGainDb + dialogBoostDb) / 20.0) : baseLin;

        int outCh = stereoDownmix ? 2 : (channels < 6 ? 6 : channels);
        var rows = new List<string>(outCh);

        if (stereoDownmix)
        {
            // 2xN downmix: L = FL + 0.7071*FC + 0.7071*SL, R = FR + 0.7071*FC + 0.7071*SR
            double cWeight = 0.70710678 * fcLin;
            double sWeight = 0.70710678 * baseLin;
            for (int r = 0; r < 2; r++)
            {
                var cols = new string[channels];
                for (int c = 0; c < channels; c++)
                {
                    double w = 0.0;
                    if (c == r) w = baseLin;
                    else if (c == fcIdx) w = cWeight;
                    else if (c >= 2 && c != fcIdx)
                    {
                        bool isLfe = (channelMask & 0x8UL) != 0 && IsChannelBitAtIndex(channelMask, 0x8UL, c);
                        if (!isLfe)
                        {
                            // Even surround -> L (row 0), odd surround -> R (row 1)
                            bool isLeftSurr = ((c - (fcIdx >= 0 ? 1 : 0)) % 2) == 0;
                            if ((r == 0 && isLeftSurr) || (r == 1 && !isLeftSurr)) w = sWeight;
                        }
                    }
                    cols[c] = FormatFloatCell(w);
                }
                rows.Add("<" + string.Join(",", cols) + ">");
            }
            return "<" + string.Join(",", rows) + ">";
        }

        // Auto MCH: map input channels to 6ch (5.1) or native Nch with zero-LFE padding for 3.0/4.0/5.0
        for (int r = 0; r < outCh; r++)
        {
            var cols = new string[channels];
            for (int c = 0; c < channels; c++)
            {
                double w = 0.0;
                if (channels == outCh)
                {
                    if (c == r) w = (c == fcIdx) ? fcLin : baseLin;
                }
                else
                {
                    // Padding 2.1 / 3.0 / 3.1 / 4.0 / 5.0 into 6ch (FL, FR, FC, LFE, SL, SR)
                    int targetSlot = MapInputChannelTo51Slot(channels, channelMask, c);
                    if (targetSlot == r) w = (c == fcIdx) ? fcLin : baseLin;
                }
                cols[c] = FormatFloatCell(w);
            }
            rows.Add("<" + string.Join(",", cols) + ">");
        }
        return "<" + string.Join(",", rows) + ">";
    }

    private static bool IsChannelBitAtIndex(ulong mask, ulong targetBit, int index)
    {
        int cur = 0;
        for (int b = 0; b < 64; b++)
        {
            ulong bit = 1UL << b;
            if ((mask & bit) == 0) continue;
            if (cur == index) return bit == targetBit;
            cur++;
        }
        return false;
    }

    private static int MapInputChannelTo51Slot(int channels, ulong mask, int inIdx)
    {
        // Standard 5.1 slots: 0=FL(0x1), 1=FR(0x2), 2=FC(0x4), 3=LFE(0x8), 4=SL/BL(0x10|0x400), 5=SR/BR(0x20|0x800)
        if (mask == 0)
        {
            if (channels == 3) return inIdx; // 3.0: FL,FR,FC
            if (channels == 4) return inIdx < 2 ? inIdx : inIdx + 2; // 4.0: FL,FR,SL,SR
            if (channels == 5) return inIdx < 3 ? inIdx : inIdx + 1; // 5.0: FL,FR,FC,SL,SR
            return inIdx;
        }
        int cur = 0;
        for (int b = 0; b < 64; b++)
        {
            ulong bit = 1UL << b;
            if ((mask & bit) == 0) continue;
            if (cur == inIdx)
            {
                return bit switch
                {
                    0x1UL => 0,
                    0x2UL => 1,
                    0x4UL => 2,
                    0x8UL => 3,
                    0x10UL or 0x400UL => 4,
                    0x20UL or 0x800UL => 5,
                    _ => inIdx < 6 ? inIdx : 5
                };
            }
            cur++;
        }
        return inIdx < 6 ? inIdx : 5;
    }

    private static string FormatFloatCell(double v)
    {
        if (Math.Abs(v) < 1e-6) return "(float)0.0";
        return "(float)" + v.ToString("0.0000", CultureInfo.InvariantCulture);
    }
}
