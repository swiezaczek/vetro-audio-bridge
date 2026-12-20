using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AudioBridge;

namespace AudioBridge.Tests;

public static partial class TestRunner
{
    private sealed class MockSpatialSysOps : ISpatialSysOps
    {
        public bool Armv7 { get; set; } = true;
        public AlsaDiscoveryPlan Plan { get; set; } = CreateSyntheticAlsaPlan();
        public int? PmState { get; set; } = 1;
        public int? SourceType { get; set; } = 0;
        public bool DebugfsMountOk { get; set; } = true;
        public int FinitRc { get; set; } = 0;
        public bool Loaded { get; set; }
        public int DiscoveryCalls { get; private set; }
        public int FinitCalls { get; private set; }
        public int DeleteCalls { get; private set; }
        public int OpenCalls { get; private set; }
        public int CloseCalls { get; private set; }
        public List<(uint Op, uint Arg0, uint Arg1, int PayloadLen, byte[] FirstBytes)> Commands { get; } = new();
        public uint FakeAtmosPresent { get; set; } = 1;
        public uint FakeDec0Codec { get; set; } = 0x37;
        public uint FakeVr2438Rp { get; set; } = 0x6BAE3000;
        public uint FakeVr243cWp { get; set; } = 0x6BAE3000;
        public uint FakeEarcState { get; set; } = 7;
        private ulong _monoNs = 1_000_000_000UL;
        public void AdvanceMonoNs(ulong deltaNs) { _monoNs += deltaNs; }

        public bool IsArmv7Linux() => Armv7;
        public AlsaDiscoveryPlan RunDiscovery() { DiscoveryCalls++; return Plan; }
        public bool IsModuleLoaded(string modName) => Loaded;
        public int FinitModule(string modName, byte[] koBytes, out int errno)
        {
            FinitCalls++;
            errno = FinitRc == 0 ? 0 : 1;
            if (FinitRc == 0) Loaded = true;
            return FinitRc;
        }
        public int DeleteModule(string modName, out int errno)
        {
            DeleteCalls++;
            Loaded = false;
            errno = 0;
            return 0;
        }
        public bool EnsureDebugfsMounted() => DebugfsMountOk;
        public int OpenDebugfs(out int errno) { OpenCalls++; errno = 0; return 42; }
        public void CloseDebugfs(int fd) { CloseCalls++; }
        public int WriteDebugfs(int fd, ReadOnlySpan<byte> data, out int errno)
        {
            errno = 0;
            if (data.Length < VabProtocol.CMD_HDR_SIZE) { errno = 22; return -1; }
            uint magic = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(0, 4));
            if (magic != VabProtocol.CMD_MAGIC) { errno = 22; return -1; }
            uint op = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(4, 4));
            uint arg0 = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(8, 4));
            uint arg1 = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(12, 4));
            int pLen = (op == VabProtocol.OP_PUSH_MAT || op == VabProtocol.OP_PUSH_PCM || op == VabProtocol.OP_LOOPBACK_TEST)
                ? (int)arg1
                : 0;
            byte[] first = pLen > 0 && data.Length >= VabProtocol.CMD_HDR_SIZE + Math.Min(16, pLen)
                ? data.Slice(VabProtocol.CMD_HDR_SIZE, Math.Min(16, pLen)).ToArray()
                : Array.Empty<byte>();
            Commands.Add((op, arg0, arg1, pLen, first));
            if (op == VabProtocol.OP_PUSH_MAT)
            {
                FakeVr243cWp += (uint)pLen;
                FakeVr2438Rp += (uint)pLen;
            }
            return data.Length;
        }
        public int ReadDebugfs(int fd, Span<byte> dst, out int errno)
        {
            errno = 0;
            if (dst.Length < VabKernelStatus.SIZE) return -1;
            dst.Slice(0, VabKernelStatus.SIZE).Clear();
            BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(0x00, 4), VabKernelStatus.MAGIC_SBAV);
            BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(0x04, 4), 1u);
            BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(0x08, 4), 1u); // mode=V2b
            uint stateFlags = 1u | ((FakeEarcState & 0xFu) << 16) | (FakeEarcState == 7u ? 0x1000u : 0u);
            BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(0x0c, 4), stateFlags); // flags + earc_state
            BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(0x10, 4), FakeVr2438Rp);
            BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(0x14, 4), FakeVr243cWp);
            BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(0x18, 4), FakeAtmosPresent);
            BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(0x1c, 4), FakeDec0Codec);
            return VabKernelStatus.SIZE;
        }
        public bool TryAcquireModuleLock(int timeoutMs, out IDisposable? acquired, out string error)
        {
            acquired = null; error = ""; return true;
        }
        public int? GetPmState() => PmState;
        public int? GetSourceType() => SourceType;
        public List<bool> MuteWrites { get; } = new();
        public ulong MonotonicNs() { _monoNs += 10_000_000UL; return _monoNs; }
        public void SleepMs(int ms) { }
        public bool SetMainOutMute(bool muted) { MuteWrites.Add(muted); return true; }
    }

    internal static AlsaDiscoveryPlan CreateSyntheticAlsaPlan() => new()
    {
        Ok = true,
        Vermagic = "5.4.77, release SMP preempt mod_unload ARMv7 ",
        FirmwareKey = "5.4.77:test:test",
        ThisModuleSize = 0x200,
        ThisModuleNameOffset = 0x0c,
        ThisModuleInitOffset = 0xd8,
        ThisModuleExitOffset = 0x1d8,
        AnchorSymOff = 0x2fd0c,
        HasAeGetCodecExport = true,
        AudioRegAddrGetOff = 0x1544,
        AeOpenOff = 0x1000, AeStartOff = 0x1100, AeStopOff = 0x1200,
        AePauseOff = 0x1300, AeResumeOff = 0x1400, AeCloseOff = 0x1500,
        AeSetPortOff = 0x1600, TrySetDecUseOff = 0x1700, ReleaseDecUseOff = 0x1800,
        AioOpenOff = 0x2000, AioCloseOff = 0x2100, AioStartI2sOff = 0x2200,
        AioStopI2sOutOff = 0x2300, AioStartI2sOutOff = 0x2400, AioGetI2sOutParamOff = 0x2500,
        AioStartI2sInOff = 0x2600, AioStopI2sInOff = 0x2700, AioGetI2sInParamOff = 0x2800,
        InfoUpdateToEarcTxOff = 0x3000, DigitalOutTypeUpdateOff = 0x3100, DigitalOutRestartOff = 0x3200,
        LldAioDmaSetOff = 0x3300, LldAioDmaGetOff = 0x3400, LldAioI2sSetOff = 0x3480, LldAioI2sRxBsModeSetOff = 0x34C0, LldAioI2sRxDmaIntOff = 0x3500,
        LldAioIsrDisableOff = 0x3600, LldAioSetLoopBackOff = 0x3700, HdmiInInfoOff = 0x3800,
        SetMchPcmChNumOff = 0x3900, GetMchPcmChNumOff = 0x3a00,
        SpdifOutFormatGetOff = 0x6978, SpdifMovwRelOff = 0x0c, SpdifMovtRelOff = 0x14,
        SpdifMovwMaskPattern = 0xE3003000u, SpdifMovtMaskPattern = 0xE3403000u,
        SpdifBypassRelOff = 0x94, PrevSpdifBypassRelOff = 0x28,
        HasHdmiV3Info = true, EarcInfoMovwRelOff = 0x0c, EarcInfoMovtRelOff = 0x14,
        EarcInfoMovwMaskPattern = 0xE3003000u, EarcInfoMovtMaskPattern = 0xE3403000u,
        DrvHrxOffset = 0xB0C, HrxIsOclOffset = 0xA, HrxEarcStateOffset = 0x229B0,
        HrxSubf2Offset = 0x22C26, HrxHdmiRegsOffset = 0x22E04,
        HasDebugfsExports = true, HasCopyUserExports = true
    };

    private static byte[] MakeTrueHdAu(int payloadLen, ushort inputTiming, bool majorSync, int rateBits = 0)
    {
        int totalLen = (payloadLen + 1) & ~1;
        if (totalLen < 20) totalLen = 20;
        byte[] au = new byte[totalLen];
        int words = totalLen / 2;
        au[0] = (byte)((words >> 8) & 0x0F);
        au[1] = (byte)(words & 0xFF);
        au[2] = (byte)(inputTiming >> 8);
        au[3] = (byte)(inputTiming & 0xFF);
        if (majorSync)
        {
            au[4] = 0xF8; au[5] = 0x72; au[6] = 0x6F; au[7] = 0xBA;
            au[8] = (byte)((rateBits & 0x0F) << 4);
        }
        for (int i = 10; i < totalLen; i++) au[i] = (byte)((i * 29 + inputTiming) & 0xFF);
        return au;
    }

    private static void RunSpatialTests(Action<bool, string> Assert)
    {
        // A. Iec61937Packer: MAT 2.0 (Pc=0x0016, 61,440 B), BE16 vs LE16, SR detection, DTS-HD HBR (Pc=0x0411), Pause Burst, 0 B GC alloc
        {
            var packer = new Iec61937Packer();
            byte[] outBe = new byte[Iec61937Packer.MatFrameBytes];
            byte[] outLe = new byte[Iec61937Packer.MatFrameBytes];

            // Verify sample rate detection across all TrueHD rate codes
            foreach (var (rb, expectedSr) in new[] { (0, 48000), (1, 96000), (2, 192000), (8, 44100), (9, 88200), (10, 176400) })
            {
                byte[] auSr = MakeTrueHdAu(64, 0, majorSync: true, rateBits: rb);
                Assert(Iec61937Packer.TryParseTrueHdMajorSync(auSr, out int sr, out int auLen) && sr == expectedSr && auLen == 64,
                    $"TrueHD major sync SR detection rateBits={rb} expected={expectedSr} got={sr}");
            }
            Assert(!Iec61937Packer.TryParseTrueHdMajorSync(MakeTrueHdAu(64, 0, majorSync: false), out _, out _),
                "Non-major-sync AU must return false");

            // Feed 24 AUs @ 48 kHz -> emits exact 61,440 B MAT 2.0 BE16 frame
            bool emitted = false;
            for (int i = 0; i < 24; i++)
            {
                byte[] au = MakeTrueHdAu(512, (ushort)(i * 40), majorSync: i == 0, rateBits: 0);
                emitted = packer.FeedTrueHdAccessUnit(au, outBe, bigEndian16: true);
                if (i < 23) Assert(!emitted, $"MAT 2.0 must not emit before AU 24 (i={i})");
            }
            Assert(emitted, "MAT 2.0 must emit on AU 24");
            // Check IEC-61937 BE16 preamble: F8 72 4E 1F 00 16 EF F0
            Assert(outBe[0] == 0xF8 && outBe[1] == 0x72 && outBe[2] == 0x4E && outBe[3] == 0x1F &&
                   outBe[4] == 0x00 && outBe[5] == 0x16 && outBe[6] == 0xEF && outBe[7] == 0xF0,
                "MAT 2.0 BE16 IEC-61937 preamble mismatch");
            // Start code @ +8, Middle code @ +30716, End code @ +61416, 8 trailing zero bytes
            Assert(outBe[8] == 0x07 && outBe[9] == 0x9E && outBe[26] == 0x77 && outBe[27] == 0xE0, "MAT 2.0 start code");
            Assert(outBe[30716] == 0xC3 && outBe[30717] == 0xC1 && outBe[30726] == 0x77 && outBe[30727] == 0xE0, "MAT 2.0 middle code");
            Assert(outBe[61416] == 0xC3 && outBe[61417] == 0xC2 && outBe[61430] == 0x97 && outBe[61431] == 0x11, "MAT 2.0 end code");
            for (int z = 61432; z < 61440; z++) Assert(outBe[z] == 0, $"MAT 2.0 trailing zero byte @{z}");

            // Repeat same 24 AUs in LE16 -> exact 16-bit byte-swap of BE16
            packer.Reset();
            for (int i = 0; i < 24; i++)
                emitted = packer.FeedTrueHdAccessUnit(MakeTrueHdAu(512, (ushort)(i * 40), majorSync: i == 0), outLe, bigEndian16: false);
            Assert(emitted, "MAT 2.0 LE16 emit");
            byte[] swappedCheck = new byte[Iec61937Packer.MatFrameBytes];
            Iec61937Packer.Swap16Copy(outBe, swappedCheck);
            Assert(outLe.SequenceEqual(swappedCheck), "MAT 2.0 LE16 must equal exact 16-bit byte-swap of BE16");

            // Cross-check against real S90C MAT reference clips on E:\tmp if available
            const string refBePath = @"E:\tmp\s90c_spatial_rd\poc\v2b_16f_be16.spdif";
            const string refLePath = @"E:\tmp\s90c_spatial_rd\poc\v2b_16f.spdif";
            if (File.Exists(refBePath) && File.Exists(refLePath))
            {
                byte[] refBe = File.ReadAllBytes(refBePath);
                byte[] refLe = File.ReadAllBytes(refLePath);
                Assert(refBe.Length >= 61440 && refBe.Length == refLe.Length, "ref MAT spdif length");
                // Verify our preamble + start/middle/end markers match FFmpeg's real MAT 2.0 frame byte-for-byte!
                Assert(refBe.AsSpan(0, 28).SequenceEqual(outBe.AsSpan(0, 28)), "MAT 2.0 preamble + 20B start code vs FFmpeg ref");
                Assert(refBe.AsSpan(30716, 12).SequenceEqual(outBe.AsSpan(30716, 12)), "MAT 2.0 12B middle code vs FFmpeg ref");
                Assert(refBe.AsSpan(61416, 24).SequenceEqual(outBe.AsSpan(61416, 24)), "MAT 2.0 16B end code + 8B tail vs FFmpeg ref");
                byte[] refSwapped = new byte[61440];
                Iec61937Packer.Swap16Copy(refBe.AsSpan(0, 61440), refSwapped);
                Assert(refLe.AsSpan(0, 61440).SequenceEqual(refSwapped), "FFmpeg LE16 vs BE16 ref swap identity");
            }

            // DTS-HD MA / DTS:X HBR (Core 0x7FFE8001 + ExSS 0x64582025, Pc=0x0411, 32,768 B)
            byte[] dtsFrame = new byte[2013 + 1024];
            dtsFrame[0] = 0x7F; dtsFrame[1] = 0xFE; dtsFrame[2] = 0x80; dtsFrame[3] = 0x01;
            // FSIZE = 2012 (=> 2013 bytes): bits 13..12 in byte[5] & 3, bits 11..4 in byte[6], bits 3..0 in byte[7] >> 4
            int fsizeVal = 2012;
            dtsFrame[5] = (byte)((fsizeVal >> 12) & 0x03);
            dtsFrame[6] = (byte)((fsizeVal >> 4) & 0xFF);
            dtsFrame[7] = (byte)((fsizeVal & 0x0F) << 4);
            // ExSS @ 2013 (non-blown-up, nExtSSSize = 1023 => 1024 bytes)
            dtsFrame[2013] = 0x64; dtsFrame[2014] = 0x58; dtsFrame[2015] = 0x20; dtsFrame[2016] = 0x25;
            dtsFrame[2018] = 0x00; // blownUp = 0
            uint exWord = (1023u << 13);
            BinaryPrimitives.WriteUInt32BigEndian(dtsFrame.AsSpan(2019, 4), exWord);
            Assert(Iec61937Packer.TryParseDtsHdFrame(dtsFrame, out int cBytes, out int eBytes, out int tBytes) &&
                   cBytes == 2013 && eBytes == 1024 && tBytes == 3037,
                $"DTS-HD Core+ExSS parse failed: core={cBytes} exss={eBytes} total={tBytes}");

            byte[] dtsBurstBe = new byte[Iec61937Packer.DtsHdHbrBurstBytes];
            int dtsWritten = packer.PackDtsHdHbr(dtsFrame, dtsBurstBe, bigEndian16: true);
            Assert(dtsWritten == 32768, "DTS-HD HBR burst size must be 32768");
            Assert(dtsBurstBe[0] == 0xF8 && dtsBurstBe[1] == 0x72 && dtsBurstBe[2] == 0x4E && dtsBurstBe[3] == 0x1F &&
                   dtsBurstBe[4] == 0x04 && dtsBurstBe[5] == 0x11, "DTS-HD HBR Pc=0x0411 preamble");
            Assert(dtsBurstBe[8] == 0x01 && dtsBurstBe[16] == 0xFE && dtsBurstBe[17] == 0xFE &&
                   BinaryPrimitives.ReadUInt16BigEndian(dtsBurstBe.AsSpan(18, 2)) == dtsFrame.Length,
                "DTS-HD 12B sync header & frame length");
            Assert(dtsBurstBe.AsSpan(20, dtsFrame.Length).SequenceEqual(dtsFrame), "DTS-HD HBR payload preservation");

            // Pause Burst Pc=0x0003
            byte[] pauseBuf = new byte[61440];
            Iec61937Packer.WritePauseBurst(pauseBuf, bigEndian16: true, 61440);
            Assert(pauseBuf[0] == 0xF8 && pauseBuf[1] == 0x72 && pauseBuf[4] == 0x00 && pauseBuf[5] == 0x03 && pauseBuf[7] == 0x20,
                "IEC-61937 Pause Burst BE16");

            // Zero-GC allocation proof in hot loop!
            byte[] reuseAu = MakeTrueHdAu(256, 0, majorSync: true);
            packer.Reset();
            // Warmup JIT
            packer.FeedTrueHdAccessUnit(reuseAu, outBe, true);
            packer.PackDtsHdHbr(dtsFrame, dtsBurstBe, false);
            Iec61937Packer.WritePauseBurst(pauseBuf, false, 61440);
            packer.Reset();
            long allocBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 24; i++) packer.FeedTrueHdAccessUnit(reuseAu, outBe, true);
            for (int i = 0; i < 10; i++) packer.PackDtsHdHbr(dtsFrame, dtsBurstBe, false);
            for (int i = 0; i < 10; i++) Iec61937Packer.WritePauseBurst(pauseBuf, false, 61440);
            long allocAfter = GC.GetAllocatedBytesForCurrentThread();
            Assert(allocAfter - allocBefore == 0, $"Iec61937Packer hot loop must allocate 0 bytes, allocated {allocAfter - allocBefore} B");
        }

        // B. Trampoline Spatial Cave (libgstreamer-1.0.so.0 single-page cave) & HDR spatial fields + 0-regression proof
        {
            Assert(Trampoline.SPATIAL_CAVE_LEN == 1100 && Trampoline.OFF_GST_SPATIAL_CAVE + (uint)Trampoline.SPATIAL_CAVE_LEN <= Trampoline.OFF_GST_SPATIAL_CAVE_END,
                "Spatial cave geometry inside libgstreamer-1.0.so.0 r-xp tail");
            Assert((Trampoline.OFF_GST_SPATIAL_CAVE >> 12) == ((Trampoline.OFF_GST_SPATIAL_CAVE + (uint)Trampoline.SPATIAL_CAVE_LEN - 1) >> 12),
                "Spatial cave must sit in a single 4 KiB page");

            var spSyms = new Trampoline.SpatialCaveSymbols(
                0x71010001u, 0x71020001u, 0x71030001u, 0x72010001u, 0x72020001u, 0x72030001u, 0x71040001u, 0x72040001u, 0x71050001u);
            byte[] cave = Trampoline.BuildSpatialCave(spSyms);
            Assert(cave.Length == Trampoline.SPATIAL_CAVE_LEN, "BuildSpatialCave length");
            Assert(BinaryPrimitives.ReadUInt32LittleEndian(cave.AsSpan((int)Trampoline.SPATIAL_TABLE_REL, 4)) == 0x71010001u,
                "BuildSpatialCave FnFactoryMake");
            Assert(BinaryPrimitives.ReadUInt32LittleEndian(cave.AsSpan((int)Trampoline.SPATIAL_TABLE_REL + 0x18, 4)) == 0x71040001u,
                "BuildSpatialCave FnStructGetName");
            Assert(BinaryPrimitives.ReadUInt32LittleEndian(cave.AsSpan((int)Trampoline.SPATIAL_TABLE_REL + 0x1c, 4)) == 0x72040001u,
                "BuildSpatialCave FnMunmap");
            Assert(BinaryPrimitives.ReadUInt32LittleEndian(cave.AsSpan((int)Trampoline.SPATIAL_TABLE_REL + 0x20, 4)) == 0x71050001u,
                "BuildSpatialCave FnSetArg");
            Assert(System.Text.Encoding.ASCII.GetString(cave, (int)Trampoline.SPATIAL_TABLE_REL + 0x24, 20) == "/dev/shm/vab_es_ring",
                "BuildSpatialCave shm path");
            Assert(System.Text.Encoding.ASCII.GetString(cave, (int)Trampoline.SPATIAL_TABLE_REL + 0x39, 8) == "fakesink",
                "BuildSpatialCave fakesink string");
            Assert(System.Text.Encoding.ASCII.GetString(cave, (int)Trampoline.SPATIAL_TABLE_REL + 0x60, 9) == "ts-offset",
                "BuildSpatialCave ts-offset string");
            Assert(System.Text.Encoding.ASCII.GetString(cave, (int)Trampoline.SPATIAL_TABLE_REL + 0x6f, 8) == "channels",
                "BuildSpatialCave channels string");

            // Verify live-teardown 4B retired spatial tap stub recognizer (02207047 = movs r0, #2; bx lr; 0 memory derefs!)
            Assert(Trampoline.CodeSpatialTapRetiredStub.Length == 4 &&
                   Trampoline.CodeSpatialTapRetiredStub.SequenceEqual(Compat.FromHexString("02207047")),
                "CodeSpatialTapRetiredStub must be 4B movs r0,#2; bx lr");
            byte[] retiredSpatial = new byte[Trampoline.SPATIAL_CAVE_LEN];
            Assert(!MusePatcher.IsRetiredSpatialCave(retiredSpatial), "All-zero spatial cave is stock, not retired");
            Buffer.BlockCopy(Trampoline.CodeSpatialTapRetiredStub, 0, retiredSpatial, (int)Trampoline.SPATIAL_TAP_REL, Trampoline.CodeSpatialTapRetiredStub.Length);
            Assert(MusePatcher.IsRetiredSpatialCave(retiredSpatial), "Retired 4B CodeSpatialTap stub must be recognized");
            retiredSpatial[0] = 0xAA;
            Assert(!MusePatcher.IsRetiredSpatialCave(retiredSpatial), "Stray byte outside 4B retired spatial tap window must be rejected");

            var cfgOff = new DspConfig();
            Assert(cfgOff.HwSpatialMode == "off" && cfgOff.HwSpatialAutoFallback && cfgOff.HwAudioDelayMs == 0,
                "DspConfig spatial fail-closed defaults");
            Assert(Trampoline.ComputeHwSpatialFlags(cfgOff, true) == 0u, "Spatial flags must be 0 when off");

            // 'v2b-ms12' alias must normalize to canonical 'v2b-atmos'
            var cfgAlias = new DspConfig { Enabled = true, HwSpatialMode = "v2b-ms12" };
            cfgAlias.Clamp();
            Assert(cfgAlias.HwSpatialMode == "v2b-atmos", $"v2b-ms12 alias must normalize to v2b-atmos, got {cfgAlias.HwSpatialMode}");
            Assert(Trampoline.ComputeHwSpatialFlags(new DspConfig { Enabled = true, HwSpatialMode = "v2b-ms12" }, true) == (1u | 4u | 8u),
                "ComputeHwSpatialFlags must accept v2b-ms12 alias");

            var cfgV2b = new DspConfig { Enabled = true, HwSpatialMode = "v2b-atmos" };
            Assert(Trampoline.ComputeHwSpatialFlags(cfgV2b, false) == 0u, "Spatial flags must be 0 when ring not ready");
            Assert(Trampoline.ComputeHwSpatialFlags(cfgV2b, true) == (1u | 4u | 8u), "V2b spatial flags");
            var cfgV14 = new DspConfig { Enabled = true, HwSpatialMode = "v14-hbr" };
            Assert(Trampoline.ComputeHwSpatialFlags(cfgV14, true) == (2u | 4u | 0x18u), "V14 HBR spatial flags");
            var cfgPcm512 = new DspConfig { Enabled = true, HwSpatialMode = "v14-pcm512" };
            Assert(Trampoline.ComputeHwSpatialFlags(cfgPcm512, true) == (3u | 4u), "V14 PCM512 spatial flags");

            var syms = new MuseSymbols(1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12);
            var tvOut = new AudioOutputState(true, 0, false, false, false, false, false, false);

            // 0-regression proof: when hwSpatialMode='off' OR spatialRingReady=false, HDR+0x78/0x7c/0x80 MUST all be 0!
            byte[] hdrOff = Trampoline.BuildHdr(0x70000000u, 0x701395a0u, syms, cfgOff, Trampoline.ComputeEffectiveDsp(cfgOff, tvOut),
                mmpcmReady: true, hdrSeq: 2u, spatialRingReady: true, spatialAttachFnAddr: 0x740e6021u, spatialTapFnAddr: 0x740e6239u);
            Assert(BinaryPrimitives.ReadUInt32LittleEndian(hdrOff.AsSpan(0x78, 4)) == 0u &&
                   BinaryPrimitives.ReadUInt32LittleEndian(hdrOff.AsSpan(0x7c, 4)) == 0u &&
                   BinaryPrimitives.ReadUInt32LittleEndian(hdrOff.AsSpan(0x80, 4)) == 0u,
                "hwSpatialMode='off' must zero HDR+0x78/0x7c/0x80 (0-regression no-op in Code3A/Code3B)");

            byte[] hdrNotReady = Trampoline.BuildHdr(0x70000000u, 0x701395a0u, syms, cfgV2b, Trampoline.ComputeEffectiveDsp(cfgV2b, tvOut),
                mmpcmReady: true, hdrSeq: 2u, spatialRingReady: false, spatialAttachFnAddr: 0x740e6021u, spatialTapFnAddr: 0x740e6239u);
            Assert(BinaryPrimitives.ReadUInt32LittleEndian(hdrNotReady.AsSpan(0x78, 4)) == 0u &&
                   BinaryPrimitives.ReadUInt32LittleEndian(hdrNotReady.AsSpan(0x7c, 4)) == 0u &&
                   BinaryPrimitives.ReadUInt32LittleEndian(hdrNotReady.AsSpan(0x80, 4)) == 0u,
                "spatialRingReady=false must zero HDR+0x78/0x7c/0x80 (fail-closed fallback to Layer 0A)");

            byte[] hdr = Trampoline.BuildHdr(0x70000000u, 0x701395a0u, syms, cfgV2b, Trampoline.ComputeEffectiveDsp(cfgV2b, tvOut),
                mmpcmReady: true, hdrSeq: 2u, spatialRingReady: true, spatialAttachFnAddr: 0x740e6021u, spatialTapFnAddr: 0x740e6239u);
            Assert(BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(0x78, 4)) == (1u | 4u | 8u), "HDR+0x78 hwSpatialFlags");
            Assert(BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(0x7c, 4)) == 0x740e6021u, "HDR+0x7c spatialAttachFnAddr");
            Assert(BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(0x80, 4)) == 0x740e6239u, "HDR+0x80 spatialTapFnAddr");

            // SemanticPatcher S90C offline binary discovery: verifies Code3B/Code3A/mmf_autoplug relocation + libgstreamer cave @ 0x0e6020
            const string s90cMmf = @"E:\tmp\vna_live_re\libmmfplayer.so.0.0.0";
            const string s90cFf  = @"E:\tmp\vna_live_re\libgstffmpeg.so";
            const string s90cMmp = @"E:\tmp\vna_live_re\libgstmmpcmsink.so";
            const string s90cGst = @"E:\tmp\vna_live_re\libgstreamer-1.0.so.0.2208.0";
            if (File.Exists(s90cMmf) && File.Exists(s90cFf) && File.Exists(s90cMmp) && File.Exists(s90cGst))
            {
                var semPlan = SemanticPatcher.DiscoverFromFiles(s90cMmf, s90cFf, s90cMmp);
                Assert(semPlan.Ok, $"S90C SemanticPatcher discovery failed: {semPlan.Error}");
                bool gstCaveOk = SemanticPatcher.DiscoverSpatialCaveInLibGst(semPlan, s90cGst);
                Assert(gstCaveOk && semPlan.HasSpatialCave && semPlan.SpatialCaveOffset == Trampoline.OFF_GST_SPATIAL_CAVE,
                    $"S90C libgstreamer spatial cave discovery expected 0x{Trampoline.OFF_GST_SPATIAL_CAVE:x}, got ok={gstCaveOk} off=0x{semPlan.SpatialCaveOffset:x}");
                Assert(semPlan.Code3B.SequenceEqual(Trampoline.Code3B), "SemanticPatcher S90C Code3B must match Trampoline.Code3B byte-for-byte");
                Assert(semPlan.Code3A.SequenceEqual(Trampoline.Code3A), "SemanticPatcher S90C Code3A must match Trampoline.Code3A byte-for-byte");
                var semAp = semPlan.AllPatches.First(p => p.Label == "mmf_autoplug_truehd_noini");
                var refAp = Trampoline.BuildCodePatches().First(p => p.Label == "mmf_autoplug_truehd_noini");
                Assert(semAp.Replacement.SequenceEqual(refAp.Replacement),
                    "SemanticPatcher S90C mmf_autoplug_truehd_noini must match Trampoline reference byte-for-byte");
            }
        }

        // C. AlsaKernelDiscovery & KoHollower Spatial .ko emission (real S90C dumps + negative tests)
        {
            // Synthetic KoHollower round-trip
            var synPlan = CreateSyntheticAlsaPlan();
            byte[] roKo = KoHollower.BuildSpatialStep0RoModule(synPlan);
            byte[] spKo = KoHollower.BuildSpatialRingModule(synPlan);
            using (var rRo = KoElfStreamReader.OpenBytes(roKo, false, out string eRo))
                Assert(rRo != null && string.IsNullOrEmpty(eRo) && rRo.FindSection(".text") != null, $"vab_sp_ro.ko ELF invalid: {eRo}");
            using (var rSp = KoElfStreamReader.OpenBytes(spKo, false, out string eSp))
            {
                Assert(rSp != null && string.IsNullOrEmpty(eSp), $"vab_spatial.ko ELF invalid: {eSp}");
                var dataSec = rSp!.FindSection(".data");
                Assert(dataSec != null && dataSec.Size >= 0x84, "vab_spatial.ko .data must hold 132B file_operations");
            }

            // Real S90C dumps offline verification
            const string cmacPath = @"E:\tmp\hdmi_ref\cmac.ko";
            const string alsaPath = @"E:\tmp\qsymph_re\sdp_alsa.ko";
            const string hdmiPath = @"E:\tmp\hdmi_ref\sdp_hdmi.ko";
            if (File.Exists(cmacPath) && File.Exists(alsaPath) && File.Exists(hdmiPath))
            {
                var realPlan = AlsaKernelDiscovery.DiscoverFromFiles(cmacPath, alsaPath, hdmiPath, computeSha256: true);
                Assert(realPlan.Ok, $"Real S90C AlsaKernelDiscovery failed: {realPlan.FailClosedReason}");
                Assert(realPlan.Vermagic.Contains("ARMv7") && realPlan.Vermagic.Contains("mod_unload"), $"Real vermagic mismatch: {realPlan.Vermagic}");
                Assert(realPlan.AnchorSymOff == 0x1c2b0u, $"AnchorSymOff expected 0x1c2b0 got 0x{realPlan.AnchorSymOff:x}");
                Assert(realPlan.SpdifOutFormatGetOff == 0x6978u, $"SpdifOutFormatGetOff expected 0x6978 got 0x{realPlan.SpdifOutFormatGetOff:x}");
                Assert(realPlan.SpdifBypassRelOff == 0x94u && realPlan.PrevSpdifBypassRelOff == 0x28u,
                    $"Spdif bypass rel offsets mismatch: 0x{realPlan.SpdifBypassRelOff:x}/0x{realPlan.PrevSpdifBypassRelOff:x}");
                Assert(realPlan.HasHdmiV3Info && realPlan.DrvHrxOffset == 0xb0cu, "HDMI V3 info / drv->hrx");
                Assert(realPlan.HasDebugfsExports && realPlan.HasCopyUserExports, "debugfs & copy_user exports");

                byte[] realRoKo = KoHollower.BuildSpatialStep0RoModule(realPlan);
                byte[] realSpKo = KoHollower.BuildSpatialRingModule(realPlan);
                Assert(realRoKo.Length > 1000 && realRoKo.Length < 16384, $"vab_sp_ro.ko size unexpected: {realRoKo.Length}");
                Assert(realSpKo.Length > 2000 && realSpKo.Length < 32768, $"vab_spatial.ko size unexpected: {realSpKo.Length}");

                // Negative test: tampered ARM prologue on audio_reg_addr_get MUST fail closed
                byte[] cmacB = File.ReadAllBytes(cmacPath);
                byte[] alsaB = File.ReadAllBytes(alsaPath);
                byte[] hdmiB = File.ReadAllBytes(hdmiPath);
                using (var rAlsa = KoElfStreamReader.OpenBytes(alsaB, false, out _))
                {
                    uint filePos = rAlsa!.FindSection(".text")!.Offset + realPlan.AudioRegAddrGetOff;
                    alsaB[filePos] ^= 0xFF;
                }
                var tamperedPlan = AlsaKernelDiscovery.DiscoverFromBytes(cmacB, alsaB, hdmiB);
                Assert(!tamperedPlan.Ok && tamperedPlan.FailClosedReason.StartsWith("sdp-alsa-prologue-mismatch", StringComparison.Ordinal),
                    $"Tampered prologue must fail closed, got ok={tamperedPlan.Ok} reason={tamperedPlan.FailClosedReason}");

                // Negative test: AArch64 ELF rejected fail-closed
                byte[] a64 = new byte[64];
                a64[0] = 0x7f; a64[1] = (byte)'E'; a64[2] = (byte)'L'; a64[3] = (byte)'F';
                a64[4] = 2; a64[5] = 1; a64[16] = 1; a64[18] = 183;
                var a64Plan = AlsaKernelDiscovery.DiscoverFromBytes(a64, alsaB, hdmiB);
                Assert(!a64Plan.Ok && a64Plan.FailClosedReason == "unsupported-arch-aarch64",
                    $"AArch64 must fail closed, got {a64Plan.FailClosedReason}");
            }
        }

        // D. SpatialEsShmRing wrap-around (incl. non-8B-aligned payloads & ts-offset) & SpatialBridgeController mock lifecycle tests
        {
            using var ring = new SpatialEsShmRing();
            // Verify ts-offset string formatting & readyState handshake
            ring.SetDelayMs(-80);
            Assert(ring.ReadTsOffsetString() == "-80000000", $"ts-offset -80ms mismatch: {ring.ReadTsOffsetString()}");
            ring.SetDelayMs(150);
            Assert(ring.ReadTsOffsetString() == "150000000", $"ts-offset +150ms mismatch: {ring.ReadTsOffsetString()}");
            ring.SetDelayMs(0);
            Assert(ring.ReadTsOffsetString() == "0", $"ts-offset 0ms mismatch: {ring.ReadTsOffsetString()}");
            ring.SetReady(true);
            Assert(ring.ReadReadyState() == 2u, "readyState=2");
            ring.SetReady(false);
            Assert(ring.ReadReadyState() == 0u, "readyState=0");

            // Push packets across the 256 KiB wrap boundary with BOTH 8B-aligned and odd (4097 B) sizes!
            byte[] pat = new byte[4097];
            byte[] outBuf = new byte[4097];
            for (int iter = 0; iter < 80; iter++) // 80 * AlignUp8(24+4097) = 80 * 4128 > 262,144 B -> forces wrap!
            {
                int sz = (iter % 3 == 0) ? 4097 : ((iter % 3 == 1) ? 4096 : 13);
                for (int j = 0; j < sz; j++) pat[j] = (byte)((iter * 7 + j) & 0xFF);
                Assert(ring.TryPushPacket(pat.AsSpan(0, sz), (ulong)iter * 1000UL, VabProtocol.ESPK_FLAG_KEYFRAME, (uint)iter), $"ring push #{iter} sz={sz}");
                Assert(ring.TryPopPacket(outBuf, out int pLen, out ulong pts, out uint fl, out uint seq), $"ring pop #{iter}");
                Assert(pLen == sz && pts == (ulong)iter * 1000UL && fl == VabProtocol.ESPK_FLAG_KEYFRAME && seq == (uint)iter,
                    $"ring header mismatch #{iter} sz={sz} got={pLen}");
                Assert(outBuf.AsSpan(0, sz).SequenceEqual(pat.AsSpan(0, sz)), $"ring wrap-around payload mismatch #{iter}");
            }

            // Controller OFF -> 0 discovery, 0 module load, IsRingReady == false
            var sys = new MockSpatialSysOps();
            using var ctrl = new SpatialBridgeController(sys, ring);
            var cfg = new DspConfig { Enabled = true, HwSpatialMode = "off" };
            var snapOff = ctrl.Update(cfg);
            Assert(!snapOff.Enabled && snapOff.State == "disabled" && !ctrl.IsRingReady && sys.DiscoveryCalls == 0 && sys.FinitCalls == 0,
                "SpatialBridgeController off must do zero work");

            // Controller V2b -> discovers, loads vab_spatial.ko, sets readyState=2 & ts-offset, packs 24 TrueHD 48 kHz AUs -> OP_START_V2B + OP_PUSH_MAT
            // Also verify Tizen SmartTV default SourceType = -1 is NOT misclassified as HDMI-IN!
            sys.SourceType = -1;
            cfg.HwSpatialMode = "v2b-atmos";
            cfg.HwAudioDelayMs = -40;
            var snapReady = ctrl.Update(cfg);
            Assert(snapReady.Enabled && snapReady.State == "ready" && ctrl.IsRingReady && ring.ReadReadyState() == 2u &&
                   ring.ReadTsOffsetString() == "-40000000" && sys.FinitCalls == 1 && sys.OpenCalls == 1,
                $"V2b ready failed: {snapReady.State}/{snapReady.FailClosedReason}");
            for (int i = 0; i < 24; i++)
                Assert(ring.TryPushPacket(MakeTrueHdAu(512, (ushort)(i * 40), majorSync: i == 0, rateBits: 0), 0, 0, (uint)i), "push V2b AU");
            int drained = ctrl.DrainRingOnce(cfg);
            Assert(drained == 24, $"Expected 24 packets drained, got {drained}");
            Assert(sys.Commands.Any(c => c.Op == VabProtocol.OP_START_V2B), "OP_START_V2B not issued");
            var pushMat = sys.Commands.FirstOrDefault(c => c.Op == VabProtocol.OP_PUSH_MAT);
            Assert(pushMat.PayloadLen == 61440 && pushMat.FirstBytes[0] == 0xF8 && pushMat.FirstBytes[1] == 0x72 && pushMat.FirstBytes[5] == 0x16,
                "V2b OP_PUSH_MAT must send 61,440 B BE16 MAT 2.0");
            Assert(ctrl.IsV2bActive && ctrl.GetSnapshot().AtmosPresent && ctrl.GetSnapshot().FramesSent == 1,
                "V2b active snapshot mismatch");

            // Idle pause detection (250 ms without packets) -> OP_PAUSE_RESUME(1, 0), then auto-resume OP_PAUSE_RESUME(0, 0) on next packet!
            sys.Commands.Clear();
            sys.AdvanceMonoNs(250_000_000UL);
            ctrl.CheckIdlePause();
            Assert(sys.Commands.Count == 1 && sys.Commands[0].Op == VabProtocol.OP_PAUSE_RESUME &&
                   sys.Commands[0].Arg0 == 1u && sys.Commands[0].Arg1 == 0u && ctrl.GetSnapshot().State == "paused-v2b",
                $"Idle pause must issue OP_PAUSE_RESUME(1, 0) and state=paused-v2b, got state={ctrl.GetSnapshot().State}");
            sys.Commands.Clear();
            ring.TryPushPacket(MakeTrueHdAu(512, 0, majorSync: false, rateBits: 0), 0, 0, 97);
            ctrl.DrainRingOnce(cfg);
            Assert(sys.Commands.Count == 1 && sys.Commands[0].Op == VabProtocol.OP_PAUSE_RESUME &&
                   sys.Commands[0].Arg0 == 0u && sys.Commands[0].Arg1 == 0u && ctrl.GetSnapshot().State == "active-v2b",
                "Next packet after idle pause must auto-resume OP_PAUSE_RESUME(0, 0)");

            // Extended idle (>= 1000 ms, e.g. movie Stop/Back) -> OP_STOP releases DEC0 cleanly, and next buffer seamlessly restarts OP_START_V2B!
            sys.Commands.Clear();
            sys.AdvanceMonoNs(1_100_000_000UL);
            ctrl.CheckIdlePause();
            Assert(!ctrl.IsV2bActive && ctrl.GetSnapshot().State == "ready" &&
                   sys.Commands.Any(c => c.Op == VabProtocol.OP_STOP),
                $"Extended idle must release DEC0 via OP_STOP and return to ready, got state={ctrl.GetSnapshot().State}");
            sys.Commands.Clear();
            ring.TryPushPacket(MakeTrueHdAu(512, 0, majorSync: true, rateBits: 0), 0, 0, 96);
            ctrl.DrainRingOnce(cfg);
            Assert(ctrl.IsV2bActive && sys.Commands.Any(c => c.Op == VabProtocol.OP_START_V2B),
                "Next buffer after idle release must seamlessly restart OP_START_V2B");

            // Native sink active (e.g. switch to E-AC-3 or DTS Layer 0A) -> immediately releases DEC0 via OP_STOP!
            sys.Commands.Clear();
            var snapNative = ctrl.Update(cfg, nativeSinkActive: true);
            Assert(!ctrl.IsV2bActive && snapNative.State == "ready" && sys.Commands.Any(c => c.Op == VabProtocol.OP_STOP),
                "nativeSinkActive=true must immediately release held V2b DEC0");
            // Restart V2b briefly for subsequent seek/96kHz tests
            sys.Commands.Clear();
            ring.TryPushPacket(MakeTrueHdAu(512, 0, majorSync: true, rateBits: 0), 0, 0, 95);
            ctrl.DrainRingOnce(cfg);
            Assert(ctrl.IsV2bActive, "V2b restart before flush test");

            // Seek/flush in V2b mode must pause+flush (arg0=1, arg1=1) AND resume (arg0=0, arg1=0)
            sys.Commands.Clear();
            ring.TryPushPacket(ReadOnlySpan<byte>.Empty, 0, VabProtocol.ESPK_FLAG_FLUSH, 98);
            ctrl.DrainRingOnce(cfg);
            Assert(sys.Commands.Count == 2 &&
                   sys.Commands[0].Op == VabProtocol.OP_PAUSE_RESUME && sys.Commands[0].Arg0 == 1u && sys.Commands[0].Arg1 == 1u &&
                   sys.Commands[1].Op == VabProtocol.OP_PAUSE_RESUME && sys.Commands[1].Arg0 == 0u && sys.Commands[1].Arg1 == 0u,
                "V2b ESPK_FLAG_FLUSH must issue pause+flush then resume");

            // TrueHD 96 kHz in V2b mode -> fail-closed fallback to mmpcmsink (and ring readyState=0)!
            ring.TryPushPacket(MakeTrueHdAu(512, 0, majorSync: true, rateBits: 1), 0, 0, 99);
            ctrl.DrainRingOnce(cfg);
            var snapFb = ctrl.GetSnapshot();
            Assert(!ctrl.IsV2bActive && !snapFb.RingReady && snapFb.State == "fallback" && snapFb.FailClosedReason.Contains("96000"),
                $"TrueHD 96 kHz must fail closed in V2b, got {snapFb.State}/{snapFb.FailClosedReason}");

            // V14-HBR fail-closed when earc_state != 7 -> fallback-no-earc & IsRingReady == false & Snapshot.RingReady == false & readyState == 0!
            sys.Commands.Clear();
            sys.FakeEarcState = 0; // no eARC link
            cfg.HwSpatialMode = "v14-hbr";
            var snapNoEarc = ctrl.Update(cfg);
            Assert(snapNoEarc.State == "fallback-no-earc" && !ctrl.IsRingReady && !snapNoEarc.RingReady && ring.ReadReadyState() == 0u &&
                   snapNoEarc.FailClosedReason.Contains("earc-not-connected"),
                $"V14-HBR without earc_state==7 must fail closed to Layer 0A, got {snapNoEarc.State}/{snapNoEarc.FailClosedReason}");

            // V14-HBR recovery when earc_state == 7 -> ready + IsRingReady == true + OP_START_V14(10, 0) + OP_PUSH_MAT(32768 B LE16)
            sys.FakeEarcState = 7;
            var snapEarcOk = ctrl.Update(cfg);
            Assert(snapEarcOk.State == "ready" && ctrl.IsRingReady && ring.ReadReadyState() == 2u,
                $"V14-HBR with earc_state==7 must recover to ready, got {snapEarcOk.State}");
            byte[] dtsMini = new byte[200];
            dtsMini[0] = 0x7F; dtsMini[1] = 0xFE; dtsMini[2] = 0x80; dtsMini[3] = 0x01;
            ring.TryPushPacket(dtsMini, 0, 0, 100);
            ctrl.DrainRingOnce(cfg);
            Assert(sys.Commands.Any(c => c.Op == VabProtocol.OP_START_V14 && c.Arg0 == VabProtocol.V14_MODE_PS_MAT_HBR),
                "V14-HBR DTS-HD must issue OP_START_V14(10)");
            Assert(sys.Commands.Any(c => c.Op == VabProtocol.OP_PUSH_MAT && c.PayloadLen == 32768),
                "V14-HBR DTS-HD must push 32768 B burst");

            // V14-HBR mid-stream codec switch (DTS -> TrueHD) -> packs 24 TrueHD AUs into 61,440 B LE16 MAT 2.0
            sys.Commands.Clear();
            for (int i = 0; i < 24; i++)
                ring.TryPushPacket(MakeTrueHdAu(256, (ushort)(i * 40), majorSync: i == 0, rateBits: 0), 0, 0, (uint)(200 + i));
            ctrl.DrainRingOnce(cfg);
            Assert(sys.Commands.Any(c => c.Op == VabProtocol.OP_PUSH_MAT && c.PayloadLen == 61440),
                "V14-HBR mid-stream switch DTS -> TrueHD must emit 61,440 B MAT 2.0 burst");

            // V14-PCM512 fail-closed when earc_state != 7, then active when earc_state == 7
            sys.Commands.Clear();
            sys.FakeEarcState = 3;
            cfg.HwSpatialMode = "v14-pcm512";
            var snapPcmNoEarc = ctrl.Update(cfg);
            Assert(snapPcmNoEarc.State == "fallback-no-earc" && !ctrl.IsRingReady && ring.ReadReadyState() == 0u,
                $"V14-PCM512 without earc_state==7 must fail closed, got {snapPcmNoEarc.State}");
            sys.FakeEarcState = 7;
            sys.Commands.Clear();
            ctrl.Update(cfg);
            ring.TryPushPacket(new byte[65520], 0, 0, 101); // 2730 * 24 B (> 61440 B -> must chunk into 61440 + 4080, 0 truncation!)
            ctrl.DrainRingOnce(cfg);
            Assert(sys.Commands.Any(c => c.Op == VabProtocol.OP_START_V14 && c.Arg0 == VabProtocol.V14_MODE_PS_MCH_PCM && c.Arg1 == 0x2Fu),
                "V14-PCM512 must issue OP_START_V14(7, 0x2F)");
            var pcmPushes = sys.Commands.Where(c => c.Op == VabProtocol.OP_PUSH_PCM).ToList();
            Assert(pcmPushes.Count == 2 && pcmPushes[0].PayloadLen == 61440 && pcmPushes[1].PayloadLen == 4080,
                $"V14-PCM512 must emit 24B-aligned multi-chunk OP_PUSH_PCM (61440+4080), got count={pcmPushes.Count} lens={string.Join(",", pcmPushes.Select(x => x.PayloadLen))}");

            // Safety interlock: HDMI-IN (SourceType=13 = HDMI 1) -> auto OP_STOP
            sys.Commands.Clear();
            sys.SourceType = 13;
            var snapHdmi = ctrl.Update(cfg);
            Assert(snapHdmi.State == "paused-hdmi-in" && sys.Commands.Any(c => c.Op == VabProtocol.OP_STOP),
                $"HDMI-IN (13) must auto-stop active HW spatial stream, got {snapHdmi.State}");

            // Safety interlock: Standby (PmState=4)
            sys.SourceType = -1;
            sys.PmState = 4;
            var snapStby = ctrl.Update(cfg);
            Assert(snapStby.State == "standby", "Standby must pause HW spatial");

            // Switching back to off -> closes debugfs & deletes module
            sys.PmState = 1;
            cfg.HwSpatialMode = "off";
            var snapDone = ctrl.Update(cfg);
            Assert(!snapDone.Enabled && !sys.Loaded && sys.CloseCalls == 1 && sys.DeleteCalls == 1,
                "Mode off must close debugfs fd and rmmod vab_spatial");

            // Non-ARMv7 fail-closed
            sys.Armv7 = false;
            cfg.HwSpatialMode = "v2b-atmos";
            var snapNonArm = ctrl.Update(cfg);
            Assert(snapNonArm.State == "fail-closed" && snapNonArm.FailClosedReason == "non-armv7-linux",
                "Non-ARMv7 must fail closed");

            // Verify V2b main out mute lifecycle: unmute on start (false), mute on pause/stop (true),
            // and never re-mute when releasing for nativeSinkActive (Layer 0A / E-AC-3 fallback)
            Assert(sys.MuteWrites.Count >= 2 && sys.MuteWrites[0] == false && sys.MuteWrites.Contains(true),
                $"V2b must unmute on start and restore mute on pause/stop (writes={string.Join(",", sys.MuteWrites)})");
        }

        // E. TvDspGuard HW MS12 Atmos V2b cooperation
        {
            TvDspGuard.ResetForTest();
            var cfg = new DspConfig { Enabled = true, SoundMode = "cinema", CinemaStyle = "amplify-3d", TvDspGuardMode = "full" };
            var tvOut = new AudioOutputState(true, 0, false, false, false, false, false, false, "PCM", "off", 10, Dec0Locked: true, AtmosPresent: true, MainOutMuted: false);
            var (action, nextState, detail) = TvDspGuard.EvaluateTransition(
                enabled: true, soundMode: "cinema", mode: TvDspGuardMode.Full, hasAnyAvocWork: true,
                standaloneTvSpeakers: true, mainOutSource: 10, dec0Locked: true, sinks: new MuseSinkSnapshot(true, false),
                currentlyEngaged: false, inactiveSinceUtc: null, nowUtc: DateTime.UtcNow, hwSpatialV2bActive: true);
            Assert(action == "engage" && nextState == "active" && detail == "engaged-hw-ms12-atmos",
                $"TvDspGuard V2b transition expected engaged-hw-ms12-atmos, got {action}/{nextState}/{detail}");
            var gSnap = TvDspGuard.Update(cfg, tvOut, Trampoline.ComputeEffectiveDsp(cfg, tvOut), new MuseSinkSnapshot(true, false), hwSpatialV2bActive: true);
            Assert(!gSnap.MmpcmActive && !gSnap.ThreeDActive,
                $"TvDspGuard V2b must not treat as SW mmpcmsink or force DNSE 3D over HW Atmos (mmpcm={gSnap.MmpcmActive}, 3d={gSnap.ThreeDActive})");
            TvDspGuard.ResetForTest();
        }
    }
}
