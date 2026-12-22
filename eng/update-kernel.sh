#!/usr/bin/env bash
# Saves kernel/unkernel.cil.dll and kernel/unkernel.smp.cil.dll again: the repository's kernel (kernel/unkernel.wasm,
# built by eng/build-kernel.sh) and the SMP kernel that file carries as a patch, which several CPUs run, each
# compiled to CIL by this checkout's Rulidot.Runtime, for a guarded memory, and with the kernel's CPU for guest
# code (kernel/cpu) and its input and network drivers (kernel/modules) in the same assembly.
# Run it after eng/build-kernel.sh, or when the runtime or a built-in module has changed and the saved assemblies
# should be current again (the integration tests TheRepositorysKernelAssemblyIsCurrent,
# TheRepositorysSmpKernelAssemblyIsCurrent and TheRepositorysKernelAssembliesHoldTheKernelsCpu report stale ones). It refuses
# a kernel file that is not the one upstream/manifest.json names (kernel.sha256), and puts nothing into kernel/ that is
# not saved on the runtime it is to be saved on (eng/kernel-runtime.cs, below). Then it makes the profile of the
# Native AOT executables again (eng/aot-pgo.mibc, by eng/aot-pgo.cs: about a minute), which is of the code it was
# counted on and so of these assemblies. Commit kernel/, eng/aot-pgo.mibc and upstream/manifest.json together.
set -euo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
wasm="$root/kernel/unkernel.wasm"
want=$(sed -n '/^  "kernel": {/,/^  }/s/.*"sha256": "\(.*\)".*/\1/p' "$root/upstream/manifest.json")
have=$(sha256sum "$wasm" | cut -d' ' -f1)
if [[ "$have" != "$want" ]]; then
  echo "kernel/unkernel.wasm ($have) is not the kernel upstream/manifest.json names ($want):" >&2
  echo "  build it with eng/build-kernel.sh, which records its hash, or restore the file" >&2
  exit 1
fi
# On the oldest runtime the project supports (.NET 10): the assembly references the System.Private.CoreLib it is
# saved on, and what of a newer one is not in an older one may fail there when the code that uses it is first
# compiled (an assembly saved on a newer runtime loads on an older one all the same, and the kernel boots)
export DOTNET_ROLL_FORWARD=Major
# Where dotnet run finds no such runtime, the roll forward runs the CLI on a newer one, and the assemblies saved
# are for that one, without a word. eng/kernel-runtime.cs, an application of the projects' TargetFramework that
# dotnet run starts as it starts the CLI, says whether it runs on that .NET before anything is saved, and whether
# what was saved references that .NET's System.Private.CoreLib before anything is put into kernel/
dotnet run --file "$root/eng/kernel-runtime.cs"
saved=$(mktemp -d)
trap 'rm -rf "${saved:?}"' EXIT
(
  cd "$root"
  dotnet tool restore
  dotnet run --project eng/kernel-modules -c Release -- --standard --output "$saved"
)
dotnet run --file "$root/eng/kernel-runtime.cs" -- "$saved/unkernel.cil.dll" "$saved/unkernel.smp.cil.dll"
for name in unkernel.cil.dll unkernel.smp.cil.dll; do
  mv "$saved/$name" "$root/kernel/$name"
done
# The profile of the Native AOT executables (eng/LinkedKernel.targets), counted on the assemblies just saved: the
# workloads run the build that the publish compiles, which links them
if ! dotnet run --file "$root/eng/aot-pgo.cs" -c Release; then
  echo "the kernel's assemblies are saved, but the profile of the Native AOT executables is not made again: run" >&2
  echo "  dotnet run --file eng/aot-pgo.cs -c Release" >&2
  exit 1
fi
