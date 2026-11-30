# .NET Native AOT for ARM Linux

A small F# console application demonstrating how to cross-compile .NET 11 to a
native ARM Linux executable from a Linux or Windows host. The build uses Zig as
the native compiler/linker toolchain and LLVM's `llvm-objcopy` to strip symbols.
A separate Clang installation is not required.

The application prints the .NET version and reads the CPU model from
`/proc/cpuinfo`. It uses FSharpPlus for the string-processing example.

## Prerequisites

- **.NET 11 SDK**, with `dotnet` available on `PATH`. The build script runs through
  F# Interactive (`dotnet fsi`).
- **Zig** for the host operating system.
- **LLVM's `llvm-objcopy`**, including versioned names such as `llvm-objcopy-18`.
- **Bash** on Linux, including when building inside WSL.
- Access to NuGet during the initial package restore.

Use tool installation paths without spaces: the build deliberately removes
entries containing spaces from the child process's `PATH`, including Windows
paths inherited by WSL.

## Build

Run these commands from the repository root on Ubuntu or another Linux host:

```bash
./build.sh tools
./build.sh build
```

On Windows, from PowerShell:

```powershell
.\build.bat tools
.\build.bat build
```

The `tools` command prints the selected Zig and llvm-objcopy versions and paths.
The `build` command restores and publishes the application for **`linux-arm`**
(32-bit ARM with the hard-float ABI and glibc) by default. Use `-r` or `--runtime`
to select another runtime identifier:

```bash
./build.sh build -r linux-arm64
./build.sh build --runtime linux-musl-arm
```

The same options work with `build.bat`. A runtime option must be followed by a
value. Other arguments are not forwarded to `dotnet publish`.

To run the build inside a WSL distribution from Windows, pass `--wsl` followed
by its installed distribution name:

```powershell
.\build.bat build --wsl Ubuntu
.\build.bat build --wsl WLinux -r linux-arm64
```

This runs the same build script in the selected distribution, using its .NET 11
SDK, Zig, and llvm-objcopy. The Windows launcher also needs .NET to run the script.
The project directory is shared through WSL, and output stays in the usual
`test-arm-aot/bin/Release/net11.0/<runtime>/publish/` directory. You can list
installed distribution names with `wsl --list --quiet`. The `--wsl` option is
only supported when launching from Windows and requires a distribution name.

Both launchers call the same F# script. It can also be invoked directly:

```bash
dotnet fsi --exec build.fsx -- tools
dotnet fsi --exec build.fsx -- build
dotnet fsi --exec build.fsx -- --help
```

Publishing enables Native AOT, trimming, single-file publishing, invariant
globalization, English satellite resources, and size optimization. The build
allows up to ten minutes for the publish process.

## Output and deployment

The default Release output is:

```text
test-arm-aot/bin/Release/net11.0/linux-arm/publish/
```

When selecting another runtime, replace `linux-arm` in this path with that runtime
identifier. The deployment instructions below describe the default `linux-arm` target.

Copy the `test-arm-aot` executable to a compatible ARM Linux system and run:

```bash
chmod +x ./test-arm-aot
./test-arm-aot
```

Native AOT removes the requirement for an installed .NET runtime on the target.
The executable still depends on compatible system libraries and the ARM
hard-float loader, `/lib/ld-linux-armhf.so.3`; it is not a fully static binary.
It cannot run directly on an x64 development machine without ARM emulation.

## Tool discovery

For Zig, a valid `ZIG_BIN` environment variable takes priority. For example:

```bash
ZIG_BIN=/opt/zig/zig ./build.sh build
```

Otherwise, the script searches these installation directories recursively:

- `~/bin`, `~/bin/_compilers`, and `~/bin/compilers`.
- `D:/bin/_compilers` on Windows.
- `/opt`.

For each tool, it selects the newest reported version found in those directories.
If none is found there, it searches `PATH`. llvm-objcopy discovery accepts both
the plain executable name and numeric suffixes such as `llvm-objcopy-18`, with
`.exe` on Windows. On Linux, the selected llvm-objcopy executable's full path is
passed to MSBuild. On Windows, its filename is passed with its directory prepended
to `PATH`, because .NET's `where /Q` probe rejects drive-qualified paths. Versioned
filenames are preserved, so an unversioned alias is unnecessary.

## How cross-compilation works

The application directly imports the bundled
[PublishAotCross targets](PublishAotCross/src/PublishAotCross.targets). These
enable Zig-based linking for Linux targets from either supported host:

- **Linux:** a Bash wrapper is copied into the project's intermediate directory,
  made executable, and selected as the native linker.
- **Windows:** the existing `clang.cmd` wrapper is added to the tool search path.

The wrappers invoke `zig cc` and adjust linker arguments for Native AOT. The
targets also select the target triple; builds of `linux-arm` on both hosts use
`arm-linux-gnueabihf` because the installed Zig's glibc support does not cover
the older Thumb target mapping.

See [PublishAotCross/README.md](PublishAotCross/README.md) for the bundled
component's usage and other target mappings.

## Repository layout

| Path | Purpose |
| --- | --- |
| `test-arm-aot/Program.fs` | Console application. |
| `test-arm-aot/test-arm-aot.fsproj` | .NET 11 project, FSharpPlus dependency, and local targets import. |
| `build.fsx` | Tool discovery, child-process environment setup, and publishing. |
| `build.sh` / `build.bat` | Linux and Windows launchers. |
| `PublishAotCross/src/` | MSBuild targets, Zig wrappers, and NuGet packaging definition. |
| `PublishAotCross/test/` | Separate C# sample for the bundled cross-compilation targets. |

## Validation and current limitations

Linux-host publishing has been verified on Ubuntu 24.04 with .NET SDK 11.0.100,
Zig 0.17.1, and LLVM 18.1.8. Windows-host publishing has also been verified with
.NET SDK 11.0.100, Zig 0.17.1, and LLVM 21.1.7. The resulting files were checked as
stripped ARM hard-float ELF executables. Execution on ARM hardware was not part
of that validation.

The sample currently assumes `/proc/cpuinfo` contains a `model name` entry when
the file exists. Some ARM systems use different fields, so the sample may need
its CPU-information parsing adjusted for the target device.
