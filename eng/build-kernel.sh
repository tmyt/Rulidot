#!/usr/bin/env bash
# Builds the repository's kernel, kernel/unkernel.wasm, from source: upstream unkernel at the commit pinned in
# upstream/manifest.json (kernel.commit) with kernel/patches/*.patch applied, built by upstream's own
# kernel/build.sh (the UP kernel and the SMP kernel: wasm64 modules, of a memory64 and a table64, which this
# script optimizes as upstream's lowering to a 32-bit memory does, without the lowering), and bundled by
# upstream's bundler with the base initramfs (X.Org labels updated), command line and data disk template of the
# pinned release (release.bundle, fetched by eng/fetch-unkernel.sh) and the patch that turns the UP kernel into
# the SMP one, which several CPUs run. It then records the file's SHA-256 and the kernel's banner in
# upstream/manifest.json. Run eng/update-kernel.sh after it (kernel/unkernel.cil.dll and unkernel.smp.cil.dll) and
# commit kernel/ and upstream/manifest.json.
#
#   eng/build-kernel.sh [WORK]    WORK: where upstream is cloned and built (default: artifacts/kernel-build)
#
# The .NET 10 module linker generates the Linux ABI from the patched include/kw_emu.h, then adds
# the CPU, input and network control exports to each kernel. Upstream's KWEMU and KWEMU_SMP select
# those generated archives. No emulator or Zig build is needed.
#
# Linux only. It needs what upstream's ./setup.sh --check asks of a kernel build but Zig: clang >= 21 with clang++,
# ld.lld and the llvm-* tools, cmake, ninja, gcc, make, flex, bison, bc, m4, perl, python3, git, curl, and Node.js
# for upstream's bundler. The same clang, with ld.lld, also builds the kernel's vDSO, which is the guest's code and
# so AArch64 (kernel/patches, 0010): LLVM's release binaries and the distributions' packages have that target.
# Nothing is installed outside WORK. The first run builds upstream's patched wasm-ld (about 20 minutes on 4 cores)
# and fetches Linux and Binaryen into WORK/unkernel/vendor; a run after that takes a few minutes (vendor may be a
# link to another upstream checkout's, to share its toolchain). The same sources with the same toolchain give the
# same kernel (upstream's kernel/build.sh, "Kernels are reproducible").
#
# The kernel's release (uname -r) carries the commit it was built from, e.g. 7.3.8-rulidot-g0904ee5f1a2b
# (see LOCALVERSION below).
#
# Environment: UNKERNEL_REPO, where upstream is fetched from (default: the manifest's "upstream"; a local clone
# works); LOCALVERSION, the suffix of the kernel's release (default: the commit); and what
# upstream's kernel/build.sh reads (JOBS, LINUX_REPO, ...).
set -euo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
manifest="$root/upstream/manifest.json"
work="$(realpath -m "${1:-$root/artifacts/kernel-build}")"
src="$work/unkernel"
out="$root/kernel/unkernel.wasm"

commit=$(sed -n '/^  "kernel": {/,/^  }/s/.*"commit": "\([0-9a-f]\{40\}\)".*/\1/p' "$manifest")
repo="${UNKERNEL_REPO:-$(sed -n 's/.*"upstream": "\(.*\)".*/\1/p' "$manifest")}"
[[ -n "$commit" && -n "$repo" ]] || { echo "upstream/manifest.json: no kernel.commit (40 hex digits) or upstream" >&2; exit 1; }

# Upstream at the commit, as it is there (vendor/ is ignored by its .gitignore and stays), then Rulidot's patches
if [[ ! -e "$src/.git" ]]; then
  mkdir -p "$src"
  git -C "$src" init -q
fi
if ! git -C "$src" cat-file -e "$commit^{commit}" 2>/dev/null; then
  echo "fetching $repo at $commit"
  git -C "$src" fetch -q --depth 1 "$repo" "$commit"
fi
git -C "$src" -c advice.detachedHead=false checkout -q -f --detach "$commit"
git -C "$src" clean -q -fd -e /vendor
# (A patch that adds one of Linux's patches carries that patch's context lines, which git apply would call whitespace
# errors.)
for patch in "$root"/kernel/patches/*.patch; do
  echo "applying ${patch#"$root"/}"
  git -C "$src" apply --whitespace=nowarn "$patch"
done

# Upstream's build applies its series to Linux once and keeps the tree (the branch kw-arm64-user). After a bump
# that changes the series, or with a tree this script did not make, the branch is set aside so that the series is
# applied again: a kernel must not come from another commit's tree.
ksrc="$src/vendor/src/linux-wasm-kernel"
series=$(cd "$src/kernel/patches/linux" && cat series $(cat series) | sha256sum | cut -d' ' -f1)
if [[ -e "$ksrc/.git" ]] && git -C "$ksrc" rev-parse -q --verify kw-arm64-user >/dev/null &&
  [[ "$(git -C "$ksrc" config --get rulidot.series || true)" != "$series" ]]; then
  echo "the Linux tree in $ksrc was made from another patch series: applying this commit's again"
  git -C "$ksrc" reset -q --hard
  git -C "$ksrc" -c advice.detachedHead=false checkout -q --detach
  git -C "$ksrc" branch -q -M kw-arm64-user kw-arm64-user-old
fi

# The toolchain and the kernel tree when they are missing, then the UP kernel (vmlinux, and the vmlinux32.wasm that
# upstream lowers it to, which is not used) and the SMP kernel of the same tree. No base initramfs is built here, so
# upstream's script makes no bundle.
# The module linker generates the CPU imports. Linux links archives twice, so use a library
# for each variant and enable the features required by the SMP kernel's shared memory.
dotnet build "$root/eng/kernel-modules" -c Release
linker=(dotnet "$root/eng/kernel-modules/bin/Release/net10.0/KernelModules.dll")
abi="$work/cpu-module"
mkdir -p "$abi/up" "$abi/smp"
"${linker[@]}" --emit-cpu "$src/include/kw_emu.h" "$abi/imports.c"
cc=(clang --target=wasm64-unknown-unknown -O2 -ffreestanding -fno-builtin -nostdlib -Wall -Werror -I "$src/include" -c "$abi/imports.c")
"${cc[@]}" -o "$abi/up/imports.o"
"${cc[@]}" -matomics -mbulk-memory -o "$abi/smp/imports.o"
for variant in up smp; do
  llvm-ar rcsD "$abi/$variant/libcpu.a" "$abi/$variant/imports.o"
done
# The build's number in the kernel's banner (#<12 hex digits>, which a snapshot is matched against). Upstream
# makes it of the kernel tree and of kwemu's sources, which are not in this kernel: here it is made of upstream's
# commit, Rulidot's patches to it, the Linux patch series, the wasm-ld patches, the compiler and the kernel's
# end, so that it is another than that of a kernel with kwemu from the same commit, and the same for the same
# sources
export KBUILD_BUILD_VERSION="${KBUILD_BUILD_VERSION:-$({
  echo "unkernel $commit"
  echo "series $series"
  cat "$src"/kernel/patches/llvm/*.patch | sha256sum
  cat "$root"/kernel/patches/*.patch | sha256sum
  clang --version | head -1
  sha256sum < "$abi/imports.c"
  cat "$root"/eng/kernel-modules/*.cs | sha256sum
  cat "$root"/kernel/modules/{*.cs,Input/*.cs,Net/*.cs,*.csproj} | sha256sum
} | sha256sum | cut -c1-12)}"
# The kernel's release (uname -r, and the banner's "Linux version ...") names the commit of this repository it was
# built from: 7.3.8-rulidot-g<12 hex digits of HEAD>, with -dirty when the kernel's sources here (kernel/patches,
# kernel/modules, eng/kernel-modules, this script) differ from HEAD. Not Rulidot's version: that is decided when a release is
# made, after the kernel was built and committed, and a kernel goes into several releases unchanged. Linux appends
# it to its version in place of the "+" it appends without one (CONFIG_LOCALVERSION_AUTO is off). LOCALVERSION in
# the environment takes precedence, even empty (for 7.3.8 alone).
if [[ -z "${LOCALVERSION+set}" ]]; then
  LOCALVERSION="-rulidot-g$(git -C "$root" rev-parse --short=12 HEAD)"
  git -C "$root" diff --quiet HEAD -- kernel/patches kernel/modules eng/kernel-modules eng/build-kernel.sh || LOCALVERSION+="-dirty"
fi
export LOCALVERSION
echo "kernel release: <Linux version>$LOCALVERSION"
(cd "$src" && export KWEMU="$abi/up/libcpu.a" KWEMU_SMP="$abi/smp/libcpu.a" &&
  kernel/build.sh kernel && kernel/build.sh smp)
git -C "$ksrc" config rulidot.series "$series"

# The kernels as upstream builds them, wasm64 modules whose memory is a memory64 (and whose table is a table64): only
# a memory64 can be larger than 4 GiB. Upstream lowers each to a 32-bit memory and table for the engines without
# memory64 (vmlinux32.wasm: wasm-opt --memory64-lowering --table64-lowering -O2); Rulidot's host runs a memory64 of
# any size, its guarded memory masking an address where the lowered kernel wraps it to 32 bits (docs/architecture.md,
# Guarded memory). The same wasm-opt optimizes them as the lowering does, the name section kept, without lowering
# them (the pinned Binaryen that upstream's lowering fetched, or WASM_OPT), and the module linker links the built-in
# modules into the optimized ones
wasm_opt="${WASM_OPT:-$src/vendor/toolchain/binaryen/bin/wasm-opt}"
[[ -x "$wasm_opt" ]] || { echo "no wasm-opt at $wasm_opt (upstream's kernel/build.sh binaryen fetches it; or set WASM_OPT)" >&2; exit 1; }
"$wasm_opt" "$src/vendor/build/kernel/vmlinux" -g -O2 -o "$abi/up/vmlinux.wasm"
"$wasm_opt" "$src/vendor/build/kernel-smp/vmlinux" -g -O2 -o "$abi/smp/vmlinux.wasm"
vmlinux="$abi/up/kernel.wasm"
smp="$abi/smp/kernel.wasm"
"${linker[@]}" --link-builtins "$abi/up/vmlinux.wasm" "$vmlinux"
"${linker[@]}" --link-builtins "$abi/smp/vmlinux.wasm" "$smp"

# The pinned release's bundle, for the parts of it that go with the distro images of that release
bundle="$work/upstream-unkernel.wasm"
want=$(sed -n '/^    "bundle": {/,/}/s/.*"sha256": "\(.*\)".*/\1/p' "$manifest")
if [[ ! -f "$bundle" ]] || [[ "$(sha256sum "$bundle" | cut -d' ' -f1)" != "$want" ]]; then
  "$root/eng/fetch-unkernel.sh" "$bundle"
fi

# The release bundle's base initramfs, command line and data disk template, out of its custom sections
parts="$work/release-parts"
mkdir -p "$parts"
python3 -I - "$bundle" "$parts" <<'EOF'
import sys

def leb(data, at):
    value = shift = 0
    while True:
        byte = data[at]; at += 1
        value |= (byte & 0x7F) << shift; shift += 7
        if byte < 0x80: return value, at

def custom_sections(data):
    """(name, contents) for each custom section of a module."""
    if data[:8] != b"\0asm\1\0\0\0": sys.exit("not a WebAssembly module")
    at = 8
    while at < len(data):
        kind = data[at]
        size, at = leb(data, at + 1)
        if kind == 0:
            length, name_at = leb(data, at)
            yield data[name_at:name_at + length].decode(), data[name_at + length:at + size]
        at += size

bundle, out = sys.argv[1:3]
found = dict(custom_sections(open(bundle, "rb").read()))
for name in ("initrd", "cmdline", "datadisk"):
    if "unkernel." + name not in found: sys.exit(f"{bundle}: no unkernel.{name} section")
    data = found["unkernel." + name]
    if name == "initrd":
        # The pinned initramfs is a newc archive. Keep the X.Org identifiers in sync with
        # evdev without changing file sizes, archive offsets or the /dev/input/eventN paths.
        path = b"kw/layer/etc/X11/xorg.conf.d/20-kw-input.conf\0"
        pos = data.index(path)
        header = data[pos - 110:pos]
        if not header.startswith(b"070701"): sys.exit("unexpected X.Org config header in initramfs")
        size = int(header[54:62], 16)  # c_filesize
        start = (pos + len(path) + 3) & ~3
        config = data[start:start + size]
        for device in (b"keyboard", b"mouse", b"tablet"):
            old = b'Identifier "kwinput ' + device + b'"'
            if config.count(old) != 1: sys.exit(f"unexpected X.Org input configuration for {device!r}")
            config = config.replace(old, b'Identifier "Rulidot ' + device + b'"')
        if len(config) != size: sys.exit("X.Org input configuration changed size")
        data = data[:start] + config + data[start + size:]
    open(f"{out}/{name}", "wb").write(data)
EOF

# Upstream's bundler adds the patch that turns the UP kernel into the SMP kernel (unkernel.kernel.smp.kwpatch, which
# Rulidot applies for several CPUs). It refuses kernels that are not the two builds of one tree. The release
# bundle's own patch is left out: it fits only the kernel it was made from.
node "$src/kernel/tools/bundle.mjs" "$vmlinux" "$parts/initrd" -o "$out" --no-gzip --cmdline "$(cat "$parts/cmdline")" \
  --datadisk "$parts/datadisk" --smp "$smp" --smp-patch "$abi/up.kwpatch"

sha=$(sha256sum "$out" | cut -d' ' -f1)
banner=$(LC_ALL=C grep -a -o 'Linux version [ -~]*' "$vmlinux" | head -1)
[[ -n "$banner" ]] || { echo "$vmlinux: no Linux banner" >&2; exit 1; }
escaped=$(printf '%s' "$banner" | sed 's/[&|\\]/\\&/g')
sed -i "/^  \"kernel\": {/,/^  }/{s|\"sha256\": \".*\"|\"sha256\": \"$sha\"|;s|\"linuxBanner\": \".*\"|\"linuxBanner\": \"$escaped\"|}" "$manifest"
echo "built ${out#"$root"/}: $(stat -c %s "$out") bytes, SHA-256 $sha"
echo "  $banner"
echo "upstream/manifest.json has both; now run eng/update-kernel.sh (kernel/unkernel.cil.dll, unkernel.smp.cil.dll)"
