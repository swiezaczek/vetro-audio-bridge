#!/usr/bin/env python3
"""1-command community HDMI diagnostic dump verifier for vetro-audio-bridge.

Accepts a diagnostic .tar.gz/.tgz archive OR an extracted directory containing:
  - cmac.ko
  - sdp_hdmi.ko (or sdp_hdmi.ko.gz)
  - tztv_hdmi_switch_api.ko
  - hdmiedid/4K_1/{2.0,2.1FS}/hdmi* (optional; audited & simulated when present)

Runs:
  1. audio-bridge.dll --hdmi-discover-check --emit-dir <tmp>
  2. pyelftools + Capstone ARMv7 audit of all emitted .ko modules
     (vab_edid.ko, vab_lp_on.ko, vab_lp_off.ko, vab_hpd_p3.ko)
  3. Direct ARMv7 A32 machine-code simulation of emitted vab_edid_rewrite_cta on
     NULL, numBlocks < 2 (0 & 1), and every EDID template (checksum + SADs +
     DTD preservation + 2nd-pass byte-for-byte idempotency)
"""

import argparse
import gzip
import json
import os
import shutil
import struct
import subprocess
import sys
import tarfile
import tempfile

try:
    from elftools.elf.elffile import ELFFile
except ImportError:
    print("ERROR: pyelftools is required (pip install pyelftools)", file=sys.stderr)
    sys.exit(2)

try:
    from capstone import Cs, CS_ARCH_ARM, CS_MODE_ARM
except ImportError:
    print("ERROR: capstone is required (pip install capstone)", file=sys.stderr)
    sys.exit(2)


def resolve_dotnet(explicit=None):
    if explicit:
        return explicit
    env_exe = os.environ.get("DOTNET_EXE")
    if env_exe and os.path.isfile(env_exe):
        return env_exe
    home_exe = os.path.join(
        os.path.expanduser("~"),
        ".dotnet",
        "dotnet.exe" if os.name == "nt" else "dotnet",
    )
    if os.path.isfile(home_exe):
        return home_exe
    return "dotnet"


def resolve_helper_dll(repo_root, explicit=None, auto_build=True, dotnet_exe=None):
    if explicit:
        return explicit
    out_dir = os.path.join(repo_root, "helper", "bin", "DevCli")
    dll = os.path.join(out_dir, "audio-bridge.dll")
    if os.path.isfile(dll):
        return dll
    if auto_build:
        csproj = os.path.join(repo_root, "helper", "AudioBridge.csproj")
        if os.path.isfile(csproj):
            res = subprocess.run(
                [
                    dotnet_exe or resolve_dotnet(),
                    "build",
                    csproj,
                    "-c",
                    "Release",
                    "-p:DevCli=true",
                    "-o",
                    out_dir,
                    "--nologo",
                ],
                cwd=repo_root,
                capture_output=True,
                text=True,
            )
            if res.returncode == 0 and os.path.isfile(dll):
                return dll
            raise RuntimeError(f"dotnet build (DEV_CLI) failed:\n{res.stdout}\n{res.stderr}")
    raise FileNotFoundError(f"DEV_CLI audio-bridge.dll not found at {dll} (pass --dll or build with -p:DevCli=true)")


def safe_extract_tar(archive_path, dst_dir):
    dst_abs = os.path.abspath(dst_dir)
    with tarfile.open(archive_path, "r:*") as tf:
        for member in tf.getmembers():
            if member.issym() or member.islnk():
                continue
            name = member.name.lstrip("/\\")
            if not name:
                continue
            target = os.path.abspath(os.path.join(dst_abs, name))
            if not (target == dst_abs or target.startswith(dst_abs + os.sep)):
                raise ValueError(f"Blocked unsafe tar member path: {member.name}")
            if member.isdir():
                os.makedirs(target, exist_ok=True)
            elif member.isfile():
                os.makedirs(os.path.dirname(target), exist_ok=True)
                src = tf.extractfile(member)
                if src is not None:
                    with src, open(target, "wb") as out:
                        shutil.copyfileobj(src, out)


def find_dump_inputs(search_root, stage_dir):
    found = {"cmac": None, "sdp": None, "api": None, "edid_dir": None}

    def materialize(path, out_name):
        if path.lower().endswith(".gz"):
            out_path = os.path.join(stage_dir, out_name)
            with gzip.open(path, "rb") as gz, open(out_path, "wb") as out:
                shutil.copyfileobj(gz, out)
            return out_path
        return path

    # Walk sorted so shallower canonical paths win over nested temp copies
    candidates = []
    for root, dirs, files in os.walk(search_root):
        dirs[:] = sorted(d for d in dirs if d not in ("emitted", "emitted_v2", "neg_tests", "__pycache__"))
        depth = os.path.relpath(root, search_root).count(os.sep)
        if found["edid_dir"] is None:
            for mode in ("2.0", "2.1FS"):
                mdir = os.path.join(root, mode)
                if os.path.isdir(mdir) and any(
                    fn.startswith("hdmi") and os.path.isfile(os.path.join(mdir, fn))
                    for fn in os.listdir(mdir)
                ):
                    found["edid_dir"] = root
                    break
        for fn in sorted(files):
            low = fn.lower()
            full = os.path.join(root, fn)
            if low in ("cmac.ko", "cmac.ko.gz"):
                candidates.append((depth, "cmac", full))
            elif low in ("sdp_hdmi.ko", "sdp_hdmi.ko.gz"):
                candidates.append((depth, "sdp", full))
            elif low in ("tztv_hdmi_switch_api.ko", "tztv_hdmi_switch_api.ko.gz"):
                candidates.append((depth, "api", full))

    candidates.sort(key=lambda x: (x[0], x[2].lower().endswith(".gz"), x[2]))
    for _, key, path in candidates:
        if found[key] is None:
            found[key] = materialize(path, f"{key}.ko")

    return found


def parse_json_line(stdout_text):
    for line in reversed(stdout_text.splitlines()):
        s = line.strip()
        if s.startswith("{") and s.endswith("}"):
            return json.loads(s)
    raise ValueError(f"No JSON object found in helper output:\n{stdout_text}")


def load_edid_file(path):
    raw = open(path, "rb").read()
    if len(raw) >= 256 and raw[0:3] == b"\x00\xff\xff":
        return raw
    txt = raw.decode("ascii", errors="ignore")
    hex_chars = "".join(c for c in txt if c in "0123456789abcdefABCDEF")
    if len(hex_chars) < 512 or (len(hex_chars) & 1):
        raise ValueError(f"Invalid EDID file format: {path}")
    return bytes.fromhex(hex_chars)


def find_literal_pool_start(text_bytes, fval, fsz):
    """Find earliest PC-relative LDR rX, [pc, #imm12] target inside [fval, fval+fsz)."""
    pool_start = fval + fsz
    for off in range(fval, fval + fsz, 4):
        if off >= pool_start:
            break
        w = struct.unpack_from("<I", text_bytes, off)[0]
        # LDR rd, [pc, #imm12] (U=1): 0xE59Fxxxx
        if (w & 0x0FFF0000) == 0x059F0000:
            imm12 = w & 0xFFF
            target = off + 8 + imm12
            if fval <= target < fval + fsz and target < pool_start:
                pool_start = target
    return pool_start


def audit_emitted_ko(ko_path, plan, expect_exit, verbose=False):
    md = Cs(CS_ARCH_ARM, CS_MODE_ARM)
    name = os.path.basename(ko_path)
    errors = []
    info = {"file": name, "bytes": os.path.getsize(ko_path), "functions": {}, "relocs": []}

    raw = open(ko_path, "rb").read()
    if b":UEP" in raw[-64:]:
        errors.append("must not carry :UEP trailer")

    with open(ko_path, "rb") as f:
        elff = ELFFile(f)
        if elff.header["e_type"] != "ET_REL":
            errors.append(f"e_type={elff.header['e_type']} != ET_REL")
        if elff.header["e_machine"] != "EM_ARM":
            errors.append(f"e_machine={elff.header['e_machine']} != EM_ARM")
        if elff.elfclass != 32:
            errors.append(f"elfclass={elff.elfclass} != 32")

        if elff.get_section_by_name(".plt") is None or elff.get_section_by_name(".init.plt") is None:
            errors.append("missing .plt or .init.plt (CONFIG_ARM_MODULE_PLTS)")

        mi_sec = elff.get_section_by_name(".modinfo")
        if mi_sec is None:
            errors.append("missing .modinfo")
        else:
            entries = [x.decode("latin1") for x in mi_sec.data().split(b"\x00") if x]
            if "license=GPL" not in entries:
                errors.append("missing license=GPL in .modinfo")
            expected_vm = "vermagic=" + plan["vermagic"]
            if expected_vm not in entries:
                errors.append(f"vermagic mismatch in .modinfo (expected {expected_vm!r})")

        tm_sec = elff.get_section_by_name(".gnu.linkonce.this_module")
        if tm_sec is None or tm_sec["sh_size"] != plan["thisModuleSize"]:
            errors.append(f"this_module size mismatch (got {tm_sec['sh_size'] if tm_sec else None} != {plan['thisModuleSize']})")

        symtab = elff.get_section_by_name(".symtab")
        first_global = symtab["sh_info"]
        for idx, s in enumerate(symtab.iter_symbols()):
            bind = s["st_info"]["bind"]
            if idx < first_global and bind != "STB_LOCAL":
                errors.append(f"non-local sym {s.name} at idx {idx} < sh_info {first_global}")
            elif idx >= first_global and bind == "STB_LOCAL":
                errors.append(f"local sym {s.name} at idx {idx} >= sh_info {first_global}")

        rtm = elff.get_section_by_name(".rel.gnu.linkonce.this_module")
        tm_rels = [(r["r_offset"], r["r_info_type"], symtab.get_symbol(r["r_info_sym"]).name) for r in rtm.iter_relocations()]
        init_off = int(plan["thisModuleInitOffset"], 16)
        exit_off = int(plan["thisModuleExitOffset"], 16)
        if (init_off, 2, "init_module") not in tm_rels:
            errors.append(f"missing init_module reloc at 0x{init_off:x}")
        has_cleanup = any(x[2] == "cleanup_module" for x in tm_rels)
        if expect_exit and (exit_off, 2, "cleanup_module") not in tm_rels:
            errors.append(f"missing cleanup_module reloc at 0x{exit_off:x}")
        if not expect_exit and has_cleanup:
            errors.append("one-shot module must NOT emit cleanup_module relocation")

        text = elff.get_section_by_name(".text").data()
        rel_text = elff.get_section_by_name(".rel.text")
        rels_by_off = {}
        rel_names = []
        for r in rel_text.iter_relocations():
            sym = symtab.get_symbol(r["r_info_sym"])
            sname = sym.name or f"sec#{sym['st_shndx']}"
            rels_by_off[r["r_offset"]] = (r["r_info_type"], sname)
            rel_names.append((r["r_info_type"], sname))
        info["relocs"] = [s for _, s in rel_names]

        funcs = {}
        for s in symtab.iter_symbols():
            if s["st_info"]["type"] == "STT_FUNC":
                funcs[s.name] = (s["st_value"], s["st_size"])
                info["functions"][s.name] = {"offset": s["st_value"], "size": s["st_size"]}

        init_code_words = []
        for fname, (fval, fsz) in sorted(funcs.items(), key=lambda kv: kv[1][0]):
            code_end = fval + fsz if fname == "vab_edid_rewrite_cta" else find_literal_pool_start(text, fval, fsz)
            code_len = code_end - fval
            if fname == "init_module":
                init_code_words = [struct.unpack_from("<I", text, o)[0] for o in range(fval, code_end, 4)]
            insns = list(md.disasm(text[fval:code_end], fval))
            dec_bytes = sum(i.size for i in insns)
            if dec_bytes != code_len:
                errors.append(f"{fname}: undecoded code bytes ({dec_bytes}/{code_len})")
            if verbose and fname != "vab_edid_rewrite_cta":
                print(f"    --- {name}:{fname} (code=0x{code_len:x}, pool=0x{fval + fsz - code_end:x}) ---")
                for off in range(fval, fval + fsz, 4):
                    w = struct.unpack_from("<I", text, off)[0]
                    rel = rels_by_off.get(off)
                    rstr = f"  ; REL({rel[0]}) {rel[1]}" if rel else ""
                    if off < code_end:
                        ins = list(md.disasm(text[off:off + 4], off))
                        if ins:
                            print(f"      0x{off:03x}: {w:08x}  {ins[0].mnemonic:8s} {ins[0].op_str}{rstr}")
                            continue
                    print(f"      0x{off:03x}: {w:08x}  .word 0x{w:08x}{rstr}")

        # Module-specific structural safety assertions
        call_syms = [s for t, s in rel_names if t == 28]  # R_ARM_CALL
        abs_syms = [s for t, s in rel_names if t == 2]    # R_ARM_ABS32
        if name == "vab_edid.ko":
            for req in ("probe_kernel_write", "v7_flush_kern_cache_all", "msleep"):
                if req not in call_syms:
                    errors.append(f"missing R_ARM_CALL {req}")
            if "tztv_hdmi_switch_get_audio_cap" not in abs_syms:
                errors.append("missing R_ARM_ABS32 tztv_hdmi_switch_get_audio_cap")
        elif name in ("vab_lp_on.ko", "vab_lp_off.ko"):
            if call_syms.count("down_interruptible") != 1:
                errors.append(f"expected 1 down_interruptible call, got {call_syms.count('down_interruptible')}")
            if call_syms.count("up") != 2:
                errors.append(f"expected 2 balanced up calls (ok + ebusy), got {call_syms.count('up')}")
            if "tztv_hdmi_stc_earc_arc_loopback_ctrl" not in abs_syms:
                errors.append("missing anchor tztv_hdmi_stc_earc_arc_loopback_ctrl")
            if 0xE3590004 not in init_code_words or 0xE3590007 not in init_code_words:
                errors.append("missing earc_state [4..7] range guard (cmp r9, #4 / cmp r9, #7)")
            if plan.get("hasRhealAlsaSwDepFlag"):
                strb_count = init_code_words.count(0xE5C01000)  # strb r1, [r0]
                if strb_count < 2:
                    errors.append(f"RheaL vab_lp must write both loopback + alsa_sw_dep flags (saw {strb_count} strb)")
                inv_mov = 0xE3A01000 if name == "vab_lp_on.ko" else 0xE3A01001
                has_inv_write = any(
                    init_code_words[i] == inv_mov and init_code_words[i + 1] == 0xE5C01000
                    for i in range(len(init_code_words) - 1)
                )
                if not has_inv_write:
                    errors.append(f"RheaL {name} missing inverted alsa_sw_dep write ({'0' if name == 'vab_lp_on.ko' else '1'})")
            if name == "vab_lp_off.ko":
                has_hmon_one = any(
                    init_code_words[i] == 0xE3A02001 and init_code_words[i + 1] == 0xE12FFF37
                    for i in range(len(init_code_words) - 1)
                )
                if not has_hmon_one:
                    errors.append("vab_lp_off missing hrx_set_enable_arc_or_earc_hmon(ctx, 0, 1) CLKMUX reset")
        elif name.startswith("vab_hpd"):
            if "tztv_hdmi_soc_switch_request_hpd_toggle_w_time" not in call_syms:
                errors.append("missing R_ARM_CALL tztv_hdmi_soc_switch_request_hpd_toggle_w_time")
            if "tztv_hdmi_switch_get_audio_cap" not in abs_syms:
                errors.append("missing R_ARM_ABS32 tztv_hdmi_switch_get_audio_cap for Util_GetInputPort resolution")
            if 0xE12FFF37 not in init_code_words:
                errors.append("missing blx r7 call to Util_GetInputPort physical port mapper")
            if 0xE3560003 not in init_code_words:
                errors.append("missing physPort <= 3 bounds guard (cmp r6, #3)")
            if 0xE1500006 not in init_code_words:
                errors.append("missing physical earc_port_on_board comparison (cmp r0, r6)")
            if 0xE1A00006 not in init_code_words:
                errors.append("missing mov r0, r6 passing physical port to HPD toggle")
            if plan.get("hasEarcPortGuard"):
                if 0xE3E0000C not in init_code_words:
                    errors.append("missing earc_port_on_board -EACCES (mvn r0, #12) guard")

        return len(errors) == 0, errors, info, text, funcs


def run_arm_rewrite(text_bytes, func_off, edid_bytes, num_blocks=None):
    """Exact ARMv7 A32 interpreter for emitted vab_edid_rewrite_cta(u8 *edid, u32 numBlocks)."""
    mem = bytearray(0x4000)
    EDID_BASE = 0x1000
    SP_INIT = 0x3800
    RET_PC = 0xFFFFFFFC
    if edid_bytes is not None:
        mem[EDID_BASE:EDID_BASE + len(edid_bytes)] = edid_bytes
    if num_blocks is None:
        num_blocks = (len(edid_bytes) // 128) if edid_bytes is not None else 2

    regs = [0] * 16
    regs[0] = EDID_BASE if edid_bytes is not None else 0
    regs[1] = num_blocks
    regs[13] = SP_INIT
    regs[14] = RET_PC
    regs[15] = func_off
    N = Z = C = V = 0

    def cond_ok(cond):
        if cond == 0xE: return True
        if cond == 0x0: return Z == 1
        if cond == 0x1: return Z == 0
        if cond == 0x2: return C == 1
        if cond == 0x3: return C == 0
        if cond == 0x8: return C == 1 and Z == 0
        if cond == 0x9: return C == 0 or Z == 1
        if cond == 0xA: return N == V
        if cond == 0xB: return N != V
        if cond == 0xC: return Z == 0 and N == V
        if cond == 0xD: return Z == 1 or N != V
        raise RuntimeError(f"Unsupported ARM cond {cond:#x}")

    def set_sub_flags(a, b):
        nonlocal N, Z, C, V
        res = (a - b) & 0xFFFFFFFF
        N = (res >> 31) & 1
        Z = 1 if res == 0 else 0
        C = 1 if a >= b else 0
        sa = a if a < 0x80000000 else a - 0x100000000
        sb = b if b < 0x80000000 else b - 0x100000000
        sr = res if res < 0x80000000 else res - 0x100000000
        V = 1 if ((sa >= 0 and sb < 0 and sr < 0) or (sa < 0 and sb >= 0 and sr >= 0)) else 0

    steps = 0
    while regs[15] != RET_PC:
        steps += 1
        if steps > 50000:
            raise RuntimeError(f"Infinite loop at PC=0x{regs[15]:x}")
        pc = regs[15]
        w = struct.unpack_from("<I", text_bytes, pc)[0]
        regs[15] = (pc + 4) & 0xFFFFFFFF
        if not cond_ok((w >> 28) & 0xF):
            continue
        if (w & 0x0FFF0000) == 0x092D0000:  # PUSH
            mask = w & 0xFFFF
            regs[13] -= bin(mask).count("1") * 4
            addr = regs[13]
            for r in range(16):
                if mask & (1 << r):
                    struct.pack_into("<I", mem, addr, regs[r])
                    addr += 4
            continue
        if (w & 0x0FFF0000) == 0x08BD0000:  # POP
            mask = w & 0xFFFF
            addr = regs[13]
            for r in range(16):
                if mask & (1 << r):
                    regs[r] = struct.unpack_from("<I", mem, addr)[0]
                    addr += 4
            regs[13] = addr
            continue
        if (w & 0x0E000000) == 0x0A000000:  # B / BL
            imm24 = w & 0x00FFFFFF
            if imm24 & 0x800000:
                imm24 -= 0x1000000
            if w & 0x01000000:
                regs[14] = regs[15]
            regs[15] = (pc + 8 + imm24 * 4) & 0xFFFFFFFF
            continue
        if (w & 0x0F700000) in (0x05100000, 0x05000000, 0x05500000, 0x05400000):  # LDR/STR/LDRB/STRB imm
            rn, rd, imm12 = (w >> 16) & 0xF, (w >> 12) & 0xF, w & 0xFFF
            u, b, l = (w >> 23) & 1, (w >> 22) & 1, (w >> 20) & 1
            addr = (regs[rn] + imm12) if u else (regs[rn] - imm12)
            if l:
                regs[rd] = mem[addr] if b else struct.unpack_from("<I", mem, addr)[0]
            else:
                if b:
                    mem[addr] = regs[rd] & 0xFF
                else:
                    struct.pack_into("<I", mem, addr, regs[rd])
            continue
        if (w & 0x0FE00FF0) in (0x07C00000, 0x07D00000):  # LDRB/STRB reg
            rn, rd, rm = (w >> 16) & 0xF, (w >> 12) & 0xF, w & 0xF
            addr = (regs[rn] + regs[rm]) & 0xFFFFFFFF
            if (w >> 20) & 1:
                regs[rd] = mem[addr]
            else:
                mem[addr] = regs[rd] & 0xFF
            continue
        if (w & 0x0C000000) == 0x00000000:  # Data processing
            I, op, S = (w >> 25) & 1, (w >> 21) & 0xF, (w >> 20) & 1
            rn, rd = (w >> 16) & 0xF, (w >> 12) & 0xF
            if I:
                imm8 = w & 0xFF
                rot = ((w >> 8) & 0xF) * 2
                op2 = ((imm8 >> rot) | (imm8 << (32 - rot))) & 0xFFFFFFFF if rot else imm8
            else:
                rm, sh, st = w & 0xF, (w >> 7) & 0x1F, (w >> 5) & 3
                v = regs[rm]
                if st == 0: op2 = (v << sh) & 0xFFFFFFFF
                elif st == 1: op2 = v >> sh
                elif st == 2:
                    sv = v if v < 0x80000000 else v - 0x100000000
                    op2 = (sv >> sh) & 0xFFFFFFFF
                else:
                    raise RuntimeError("ROR reg unsupported")
            a = regs[rn]
            if op == 0x0: res = a & op2
            elif op == 0x2: res = (a - op2) & 0xFFFFFFFF
            elif op == 0x3: res = (op2 - a) & 0xFFFFFFFF
            elif op == 0x4: res = (a + op2) & 0xFFFFFFFF
            elif op == 0x8:
                res = a & op2
                N = (res >> 31) & 1
                Z = 1 if res == 0 else 0
                continue
            elif op == 0xA:
                set_sub_flags(a, op2)
                continue
            elif op == 0xC: res = a | op2
            elif op == 0xD: res = op2
            elif op == 0xE: res = a & (~op2 & 0xFFFFFFFF)
            elif op == 0xF: res = (~op2) & 0xFFFFFFFF
            else:
                raise RuntimeError(f"Unsupported DP op {op:#x} at {pc:#x}")
            regs[rd] = res
            if S:
                N = (res >> 31) & 1
                Z = 1 if res == 0 else 0
            continue
        raise RuntimeError(f"Unhandled ARM insn 0x{w:08x} at 0x{pc:x}")

    if regs[13] != SP_INIT:
        raise RuntimeError(f"SP leak: 0x{regs[13]:x} != 0x{SP_INIT:x}")
    out = bytes(mem[EDID_BASE:EDID_BASE + len(edid_bytes)]) if edid_bytes is not None else None
    return out, steps


def parse_cta_block1(edid_bytes):
    b1 = edid_bytes[128:256]
    if b1[0] != 0x02 or b1[1] != 0x03:
        return None
    dtd_off = b1[2]
    pos = 4
    adb_hex = ""
    vsdb_len = None
    while pos < dtd_off:
        tag = (b1[pos] >> 5) & 7
        blen = b1[pos] & 0x1F
        if pos + 1 + blen > dtd_off:
            return None
        if tag == 1 and not adb_hex:
            adb_hex = b1[pos + 1:pos + 1 + blen].hex()
        elif tag == 3 and vsdb_len is None and blen >= 3 and b1[pos + 1:pos + 4] == b"\x03\x0c\x00":
            vsdb_len = blen
        pos += 1 + blen
    if pos != dtd_off:
        return None
    dtds = []
    d = dtd_off
    while d + 18 <= 127 and (b1[d] != 0 or b1[d + 1] != 0):
        dtds.append(b1[d:d + 18])
        d += 18
    return {
        "checksum_ok": (sum(b1) & 0xFF) == 0,
        "dtd_off": dtd_off,
        "adb_hex": adb_hex,
        "vsdb_len": vsdb_len,
        "dtds": dtds,
    }


def main():
    ap = argparse.ArgumentParser(description="Verify a Samsung TV HDMI diagnostic dump (.tar.gz or directory)")
    ap.add_argument("dump_path", help="Path to .tar.gz/.tgz diagnostic dump or extracted directory")
    ap.add_argument("--dll", help="Path to audio-bridge.dll (auto-detected/built by default)")
    ap.add_argument("--dotnet", help="Path to dotnet executable")
    ap.add_argument("--verbose", "-v", action="store_true", help="Print ARMv7 disassembly of emitted modules")
    ap.add_argument("--json", action="store_true", help="Print JSON summary report")
    args = ap.parse_args()

    repo_root = os.path.abspath(os.path.join(os.path.dirname(__file__), ".."))
    dotnet_exe = resolve_dotnet(args.dotnet)
    helper_dll = resolve_helper_dll(repo_root, args.dll, auto_build=True, dotnet_exe=dotnet_exe)

    dump_path = os.path.abspath(args.dump_path)
    if not os.path.exists(dump_path):
        print(f"ERROR: dump path does not exist: {dump_path}", file=sys.stderr)
        return 2

    report = {
        "dump": dump_path,
        "verdict": "FAIL",
        "discovery": None,
        "modules": [],
        "edidSim": [],
        "edgeGuards": {},
        "errors": [],
    }

    with tempfile.TemporaryDirectory(prefix="vab_verify_hdmi_") as tmpdir:
        extract_dir = os.path.join(tmpdir, "dump")
        stage_dir = os.path.join(tmpdir, "stage")
        emit_dir = os.path.join(tmpdir, "emitted")
        os.makedirs(stage_dir, exist_ok=True)
        os.makedirs(emit_dir, exist_ok=True)

        if os.path.isdir(dump_path):
            search_root = dump_path
        else:
            os.makedirs(extract_dir, exist_ok=True)
            try:
                safe_extract_tar(dump_path, extract_dir)
            except (tarfile.TarError, OSError, ValueError) as exc:
                msg = f"Failed to extract archive {dump_path}: {exc}"
                report["errors"].append(msg)
                if args.json:
                    print(json.dumps(report, indent=2))
                else:
                    print(f"[FAIL] {msg}")
                    print("VERDICT: FAIL")
                return 1
            search_root = extract_dir

        inputs = find_dump_inputs(search_root, stage_dir)
        missing = [k for k in ("cmac", "sdp", "api") if not inputs[k]]
        if missing:
            msg = f"Missing required kernel modules in dump: {', '.join(missing)}"
            report["errors"].append(msg)
            if args.json:
                print(json.dumps(report, indent=2))
            else:
                print(f"[FAIL] {msg}")
                print("VERDICT: FAIL")
            return 1

        # 1. Run --hdmi-discover-check --emit-dir
        cmd = [
            dotnet_exe, "--roll-forward", "Major", helper_dll,
            "--hdmi-discover-check",
            inputs["cmac"], inputs["sdp"], inputs["api"],
        ]
        if inputs["edid_dir"]:
            cmd.append(inputs["edid_dir"])
        cmd.extend(["--emit-dir", emit_dir])

        proc = subprocess.run(cmd, capture_output=True, text=True)
        try:
            plan = parse_json_line(proc.stdout)
        except Exception as exc:
            msg = f"--hdmi-discover-check failed to produce JSON (rc={proc.returncode}): {exc}\nstderr: {proc.stderr}"
            report["errors"].append(msg)
            if args.json:
                print(json.dumps(report, indent=2))
            else:
                print(f"[FAIL] {msg}")
                print("VERDICT: FAIL")
            return 1

        report["discovery"] = plan
        if not plan.get("ok"):
            reason = plan.get("failClosedReason") or "unknown"
            report["errors"].append(f"discovery fail-closed: {reason}")
            if args.json:
                print(json.dumps(report, indent=2))
            else:
                print("=== HDMI DUMP VERIFICATION REPORT ===")
                print(f"Dump:        {dump_path}")
                print(f"[FAIL] Discovery rejected (fail-closed): {reason}")
                print("VERDICT: FAIL")
            return 1

        # 2. Audit all emitted .ko modules via pyelftools + Capstone
        expected_mods = [
            ("vab_edid.ko", True),
            ("vab_lp_on.ko", False),
            ("vab_lp_off.ko", False),
        ]
        if plan.get("hasHpdToggleSym") and plan.get("hasEarcPortGuard"):
            expected_mods.append(("vab_hpd_p3.ko", False))

        edid_text = None
        edid_funcs = None
        all_ok = True

        for mod_name, expect_exit in expected_mods:
            mod_path = os.path.join(emit_dir, mod_name)
            if not os.path.isfile(mod_path):
                all_ok = False
                report["errors"].append(f"expected emitted module missing: {mod_name}")
                continue
            ok, errs, info, text, funcs = audit_emitted_ko(mod_path, plan, expect_exit, verbose=args.verbose)
            info["ok"] = ok
            info["errors"] = errs
            report["modules"].append(info)
            if not ok:
                all_ok = False
                report["errors"].extend(f"{mod_name}: {e}" for e in errs)
            if mod_name == "vab_edid.ko":
                edid_text = text
                edid_funcs = funcs

        # 3. ARMv7 machine-code simulation of emitted vab_edid_rewrite_cta
        if edid_text is not None and edid_funcs and "vab_edid_rewrite_cta" in edid_funcs:
            rw_off = edid_funcs["vab_edid_rewrite_cta"][0]

            # 3a. NULL pointer safety
            out_null, steps_null = run_arm_rewrite(edid_text, rw_off, None, num_blocks=2)
            null_ok = out_null is None
            report["edgeGuards"]["nullPtr"] = {"ok": null_ok, "steps": steps_null}
            if not null_ok:
                all_ok = False
                report["errors"].append("vab_edid_rewrite_cta NULL pointer guard failed")

            # 3b. numBlocks < 2 guard (0 and 1 must leave Block 1 completely untouched!)
            sample_edid = None
            edid_files = []
            if inputs["edid_dir"]:
                for mode in ("2.0", "2.1FS"):
                    mdir = os.path.join(inputs["edid_dir"], mode)
                    if not os.path.isdir(mdir):
                        continue
                    for fn in sorted(os.listdir(mdir)):
                        full = os.path.join(mdir, fn)
                        if fn.startswith("hdmi") and os.path.isfile(full):
                            edid_files.append((f"{mode}/{fn}", full))

            if edid_files:
                sample_edid = load_edid_file(edid_files[0][1])
            else:
                # Minimal 256-byte buffer with valid CTA-861 header to exercise numBlocks < 2
                buf = bytearray(256)
                buf[128:132] = b"\x02\x03\x08\xf0"
                sample_edid = bytes(buf)

            for nb in (0, 1):
                out_nb, steps_nb = run_arm_rewrite(edid_text, rw_off, sample_edid, num_blocks=nb)
                nb_ok = out_nb == sample_edid
                report["edgeGuards"][f"numBlocks={nb}"] = {"ok": nb_ok, "steps": steps_nb}
                if not nb_ok:
                    all_ok = False
                    report["errors"].append(f"vab_edid_rewrite_cta modified EDID when numBlocks={nb}")

            # 3c. Simulate every EDID template in dump
            for rel, fpath in edid_files:
                orig = load_edid_file(fpath)
                orig_cta = parse_cta_block1(orig)
                patched, steps1 = run_arm_rewrite(edid_text, rw_off, orig)
                cta = parse_cta_block1(patched)
                patched2, steps2 = run_arm_rewrite(edid_text, rw_off, patched)

                errs = []
                if cta is None:
                    errs.append("CTA-861 DBC parse failed")
                else:
                    if not cta["checksum_ok"]:
                        errs.append("bad CTA-861 checksum")
                    sads = [cta["adb_hex"][i:i + 6] for i in range(0, len(cta["adb_hex"]), 6)]
                    for sad_name, sad_hex in (("DTS", "3d07c0"), ("DTS-HD", "5f7e03"), ("DTS:X", "5f7e01")):
                        if sad_hex not in sads:
                            errs.append(f"missing {sad_name} ({sad_hex})")
                    if orig_cta is not None and orig_cta["dtds"] != cta["dtds"]:
                        errs.append("DTDs modified/corrupted")
                if patched2 != patched:
                    errs.append("not idempotent on 2nd pass")

                sim_entry = {
                    "template": rel,
                    "ok": len(errs) == 0,
                    "steps": steps1,
                    "idemSteps": steps2,
                    "dtdOff": f"0x{cta['dtd_off']:02x}" if cta else "n/a",
                    "vsdbLen": cta["vsdb_len"] if cta else None,
                    "errors": errs,
                }
                report["edidSim"].append(sim_entry)
                if errs:
                    all_ok = False
                    report["errors"].extend(f"EDID {rel}: {e}" for e in errs)
        else:
            all_ok = False
            report["errors"].append("vab_edid_rewrite_cta missing from vab_edid.ko")

        report["verdict"] = "PASS" if all_ok else "FAIL"

    if args.json:
        print(json.dumps(report, indent=2))
    else:
        print("=== HDMI DUMP VERIFICATION REPORT ===")
        print(f"Dump:        {dump_path}")
        print(f"FirmwareKey: {plan['firmwareKey']}  (topology={plan.get('socTopology', 'unknown')})")
        print(f"Vermagic:    {plan['vermagic'].strip()}")
        print(
            f"Offsets:     WriteEDID hook=0x{int(plan['writeEdidHookOff'],16):x} ({plan['writeEdidExpectedInsn']}) | "
            f"hops={plan.get('loopbackHops')} ctxHop={plan.get('ctxHopCount')} | "
            f"earc_state={plan['hrxEarcStateOffset']} earc_port={plan.get('hrxEarcPortOffset')} "
            f"halt_sm={plan['hrxHaltSmOffset']} sem={plan.get('semPtrHopOff')}+{plan.get('semTotalOff')} "
            f"is_ocl={plan['hrxIsOclOffset'] if plan['hasIsOclGuard'] else 'none'}"
        )
        print("Emitted Modules:")
        for m in report["modules"]:
            tag = "PASS" if m["ok"] else "FAIL"
            detail = f"{m['bytes']} B, funcs={list(m['functions'].keys())}"
            if m["errors"]:
                detail += " | ERRORS: " + "; ".join(m["errors"])
            print(f"  [{tag}] {m['file']:14s} {detail}")
        print("ARMv7 Rewriter Guards:")
        for gk, gv in report["edgeGuards"].items():
            tag = "PASS" if gv["ok"] else "FAIL"
            print(f"  [{tag}] {gk:14s} ({gv['steps']} steps)")
        if report["edidSim"]:
            print(f"ARMv7 EDID Simulation ({len(report['edidSim'])} templates):")
            for e in report["edidSim"]:
                tag = "PASS" if e["ok"] else "FAIL"
                extra = f" | ERRORS: {'; '.join(e['errors'])}" if e["errors"] else ""
                print(f"  [{tag}] {e['template']:12s} dtdOff={e['dtdOff']} vsdbLen={e['vsdbLen']} ({e['steps']}/{e['idemSteps']} steps){extra}")
        else:
            print("  [SKIP] No EDID firmware templates found in dump")
        print(f"VERDICT: {report['verdict']}")

    return 0 if report["verdict"] == "PASS" else 1


if __name__ == "__main__":
    sys.exit(main())
