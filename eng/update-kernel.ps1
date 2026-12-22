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
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$wasm = Join-Path $root 'kernel/unkernel.wasm'
$manifest = Get-Content (Join-Path $root 'upstream/manifest.json') -Raw | ConvertFrom-Json
$want = $manifest.kernel.sha256
$have = (Get-FileHash $wasm -Algorithm SHA256).Hash.ToLowerInvariant()
if ($have -ne $want) {
    throw "kernel/unkernel.wasm ($have) is not the kernel upstream/manifest.json names ($want): build it with eng/build-kernel.sh (on Linux), which records its hash, or restore the file"
}
# On the oldest runtime the project supports (.NET 10): the assembly references the System.Private.CoreLib it is
# saved on, and what of a newer one is not in an older one may fail there when the code that uses it is first
# compiled (an assembly saved on a newer runtime loads on an older one all the same, and the kernel boots)
$env:DOTNET_ROLL_FORWARD = 'Major'
# Where dotnet run finds no such runtime, the roll forward runs the CLI on a newer one, and the assemblies saved
# are for that one, without a word. eng/kernel-runtime.cs, an application of the projects' TargetFramework that
# dotnet run starts as it starts the CLI, says whether it runs on that .NET before anything is saved, and whether
# what was saved references that .NET's System.Private.CoreLib before anything is put into kernel/
$saved = Join-Path ([System.IO.Path]::GetTempPath()) ([System.IO.Path]::GetRandomFileName())
try {
    dotnet run --file (Join-Path $root 'eng/kernel-runtime.cs')
    if ($LASTEXITCODE -ne 0) { throw "the kernel's assemblies would not be saved on the projects' TargetFramework's .NET (above)" }
    New-Item -ItemType Directory -Path $saved | Out-Null
    $names = 'unkernel.cil.dll', 'unkernel.smp.cil.dll'
    Push-Location $root
    try {
        dotnet tool restore
        if ($LASTEXITCODE -ne 0) { throw "restoring ILRepack failed ($LASTEXITCODE)" }
        dotnet run --project eng/kernel-modules -c Release -- --standard --output $saved
        if ($LASTEXITCODE -ne 0) { throw "linking the CPU module failed ($LASTEXITCODE)" }
    }
    finally { Pop-Location }
    $merged = $names | ForEach-Object { Join-Path $saved $_ }
    dotnet run --file (Join-Path $root 'eng/kernel-runtime.cs') -- @merged
    if ($LASTEXITCODE -ne 0) { throw "the kernel's assemblies are not saved on the projects' TargetFramework's .NET (above): kernel/ is as it was" }
    foreach ($name in $names) { Move-Item -Force (Join-Path $saved $name) (Join-Path $root "kernel/$name") }
    # The profile of the Native AOT executables (eng/LinkedKernel.targets), counted on the assemblies just saved: the
    # workloads run the build that the publish compiles, which links them
    dotnet run --file (Join-Path $root 'eng/aot-pgo.cs') -c Release
    if ($LASTEXITCODE -ne 0) {
        throw "the kernel's assemblies are saved, but the profile of the Native AOT executables is not made again ($LASTEXITCODE): run dotnet run --file eng/aot-pgo.cs -c Release"
    }
}
finally {
    Remove-Item Env:DOTNET_ROLL_FORWARD
    if (Test-Path $saved) { Remove-Item -Recurse -Force $saved }
}
