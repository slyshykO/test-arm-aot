module IsMain =
    open System
    open System.IO

    let fullPath (path: string) =
        try
            Path.GetFullPath path
        with _ ->
            $"Invalid path: {path}"

    let private comparison =
        if OperatingSystem.IsWindows() then
            StringComparison.OrdinalIgnoreCase
        else
            StringComparison.Ordinal

    // Resolve the entry path once, before this script changes its working directory.
    let private entryFile =
        let argv = fsi.CommandLineArgs

        if argv.Length > 0 then fullPath argv.[0] else ""

    let isEntryScript thisFile =
        not (String.IsNullOrWhiteSpace thisFile)
        && not (String.IsNullOrWhiteSpace entryFile)
        && String.Equals(thisFile, entryFile, comparison)

[<Literal>]
let rootDir = __SOURCE_DIRECTORY__

module Args =

    open System

    let args () =
        let argv = fsi.CommandLineArgs
        if argv.Length > 1 then argv.[1..] else [||]

    let subcommand () =
        let args = args ()

        if args.Length > 0 then
            if
                args.[0].StartsWith("--", StringComparison.OrdinalIgnoreCase)
                || args.[0].StartsWith("-", StringComparison.OrdinalIgnoreCase)
            then
                None
            else
                Some args.[0]
        else
            None

    let argsWithoutSubcommand () =
        let args = args ()

        if args.Length > 0 then
            match subcommand () with
            | Some _ -> args.[1..]
            | None -> args
        else
            [||]

    let containsArg (arg: string seq) =
        let args = argsWithoutSubcommand ()

        arg
        |> Seq.exists (fun candidate ->
            args
            |> Array.exists (fun a -> String.Equals(a, candidate, StringComparison.OrdinalIgnoreCase)))

    let getArgValue (arg: string seq) =
        let args = argsWithoutSubcommand ()

        arg
        |> Seq.tryPick (fun candidate ->
            args
            |> Array.tryFindIndex (fun a ->
                String.Equals(a, candidate, StringComparison.OrdinalIgnoreCase)
                || a.StartsWith(candidate + ":", StringComparison.OrdinalIgnoreCase))
            |> Option.bind (fun index ->
                // F# Interactive normalizes options such as "-r value" to "-r:value".
                if args.[index].StartsWith(candidate + ":", StringComparison.OrdinalIgnoreCase) then
                    Some(args.[index].Substring(candidate.Length + 1))
                elif index + 1 < args.Length then
                    Some args.[index + 1]
                else
                    None))

    let hasSubcommand (sub: string) =
        match subcommand () with
        | Some s when String.Equals(s, sub, StringComparison.OrdinalIgnoreCase) -> true
        | _ -> false

    let helpRequested () =
        fsi.CommandLineArgs
        |> Array.exists (function
            | "-h"
            | "--help" -> true
            | _ -> false)

module ToolDiscovery =
    open System
    open System.Collections.Generic
    open System.Diagnostics
    open System.IO
    open System.Numerics
    open System.Text.RegularExpressions

    type Tool =
        {
            Executable: string
            Version: string
        }

        member this.BinDirectory = Path.GetDirectoryName this.Executable

    let private isWindows = OperatingSystem.IsWindows()

    let private homeDir =
        Environment.GetFolderPath Environment.SpecialFolder.UserProfile

    let private pathComparer =
        if isWindows then
            StringComparer.OrdinalIgnoreCase
        else
            StringComparer.Ordinal

    let searchDirectories () =
        [
            if not (String.IsNullOrWhiteSpace homeDir) then
                Path.Combine(homeDir, "bin")
                Path.Combine(homeDir, "bin", "_compilers")
                Path.Combine(homeDir, "bin", "compilers")
            if isWindows then
                "D:/bin/_compilers"
            "/opt"
        ]

    let private executableName name =
        if isWindows then name + ".exe" else name

    let private normalizePath (path: string) =
        let path = path.Trim().Trim('"')

        let path =
            if path.StartsWith("~/") || path.StartsWith("~\\") then
                Path.Combine(homeDir, path.Substring 2)
            else
                path

        Path.GetFullPath path

    let private versionPattern =
        @"\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?(?:\+[0-9A-Za-z.-]+)?"

    // Ignore build metadata; compare numeric prerelease identifiers numerically.
    // A release sorts after prereleases with the same major/minor/patch version.
    let private versionKey (version: string) =
        let parts = version.Split('+').[0].Split([| '-' |], 2)

        let prerelease =
            if parts.Length = 1 then
                []
            else
                parts.[1].Split('.')
                |> Array.map (fun part ->
                    match BigInteger.TryParse part with
                    | true, number -> Choice1Of2 number
                    | _ -> Choice2Of2 part)
                |> Array.toList

        Version.Parse parts.[0], parts.Length = 1, prerelease

    let private tryProbe name path =
        try
            if String.IsNullOrWhiteSpace path then
                None
            else
                let path = normalizePath path

                if not (File.Exists path) then
                    None
                else
                    let startInfo =
                        ProcessStartInfo(
                            FileName = path,
                            Arguments = (if name = "zig" then "version" else "--version"),
                            UseShellExecute = false,
                            CreateNoWindow = true,
                            RedirectStandardOutput = true,
                            RedirectStandardError = true
                        )

                    use child = new Process(StartInfo = startInfo)

                    if not (child.Start()) then
                        None
                    else
                        let stdout = child.StandardOutput.ReadToEndAsync()
                        let stderr = child.StandardError.ReadToEndAsync()

                        if not (child.WaitForExit 5000) then
                            child.Kill(true)
                            None
                        else
                            let output = stdout.GetAwaiter().GetResult()
                            let errors = stderr.GetAwaiter().GetResult()

                            let pattern =
                                if name = "zig" then
                                    "^\\s*(" + versionPattern + ")\\s*$"
                                else
                                    @"\bLLVM version\s+(" + versionPattern + ")"

                            let result = Regex.Match(output + "\n" + errors, pattern, RegexOptions.IgnoreCase)

                            if child.ExitCode = 0 && result.Success then
                                let tool =
                                    {
                                        Executable = path
                                        Version = result.Groups.[1].Value
                                    }
                                // Reject version strings we cannot order.
                                versionKey tool.Version |> ignore
                                Some tool
                            else
                                None
        with _ ->
            None

    // Follow installation links, but visit their real directories only once to
    // avoid cycles and rescanning overlapping roots such as ~/bin/_compilers.
    let private installationDirectories roots =
        let visited = HashSet<string>(pathComparer)

        let rec scan path =
            seq {
                let directory =
                    try
                        let info = DirectoryInfo(normalizePath path)

                        if not info.Exists then
                            None
                        elif info.Attributes.HasFlag FileAttributes.ReparsePoint then
                            let target = info.ResolveLinkTarget(true)
                            if isNull target then None else Some target.FullName
                        else
                            Some info.FullName
                    with _ ->
                        None

                match directory with
                | Some directory when visited.Add directory ->
                    yield directory

                    let children =
                        try
                            Directory.GetDirectories directory
                        with
                        | :? IOException -> [||]
                        | :? UnauthorizedAccessException -> [||]

                    for child in Array.sort children do
                        yield! scan child
                | _ -> ()
            }

        roots |> Seq.collect scan

    let private pathDirectories () =
        match Environment.GetEnvironmentVariable "PATH" with
        | null -> Seq.empty
        | value ->
            value.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            |> Seq.choose (fun path ->
                try
                    if String.IsNullOrWhiteSpace path then
                        None
                    else
                        Some(normalizePath path)
                with _ ->
                    None)

    let private executablePaths name directory =
        seq {
            yield Path.Combine(directory, executableName name)

            if name = "llvm-objcopy" then
                let versioned =
                    try
                        Directory.GetFiles(directory, "llvm-objcopy-*")
                    with
                    | :? IOException -> [||]
                    | :? UnauthorizedAccessException -> [||]

                let pattern =
                    if isWindows then
                        @"^llvm-objcopy-[0-9]+\.exe$"
                    else
                        @"^llvm-objcopy-[0-9]+$"

                let options =
                    if isWindows then
                        RegexOptions.IgnoreCase
                    else
                        RegexOptions.None

                yield!
                    versioned
                    |> Array.filter (fun path -> Regex.IsMatch(Path.GetFileName path, pattern, options))
                    |> Array.sort
        }

    let private newestIn name directories =
        let seen = HashSet<string>(pathComparer)

        directories
        |> Seq.collect (executablePaths name)
        |> Seq.filter seen.Add
        |> Seq.choose (tryProbe name)
        |> Seq.fold
            (fun best candidate ->
                match best with
                | Some current when versionKey current.Version >= versionKey candidate.Version -> best
                | _ -> Some candidate)
            None

    let private findInstalled name =
        match searchDirectories () |> installationDirectories |> newestIn name with
        | Some tool -> Some tool
        // PATH is a fallback; inspect its entries directly, without recursion.
        | None -> pathDirectories () |> newestIn name

    let findZig () =
        match Environment.GetEnvironmentVariable "ZIG_BIN" |> tryProbe "zig" with
        | Some tool -> Some tool
        | None -> findInstalled "zig"

    let findLlvmObjcopy () = findInstalled "llvm-objcopy"

    let printTools () =
        for name, findTool in [ "Zig", findZig; "llvm-objcopy", findLlvmObjcopy ] do
            match findTool () with
            | Some tool -> printfn "%s %s: %s" name tool.Version tool.Executable
            | None ->
                eprintfn "%s not found in the compiler directories or PATH." name
                Environment.ExitCode <- 1

module RunCmd =
    open System
    open System.Diagnostics


    [<Literal>]
    let processTimeoutMs = 600000

    let isWindows =
        let pID = Environment.OSVersion.Platform
        pID = PlatformID.Win32NT || pID = PlatformID.Win32Windows

    let isUnix =
        let pID = Environment.OSVersion.Platform
        pID = PlatformID.Unix

    let shell () =
        if isWindows then "cmd.exe" else "/bin/sh"

    let shellCmdArg () = if isWindows then "/C" else "-c"

    let run (exe: string) (runArgs: string seq) (extraEnvVars: (string * string) seq option) =

        let startInfo = ProcessStartInfo(exe, runArgs)

        let origPath =
            Environment.GetEnvironmentVariable "PATH"
            |> Option.ofObj
            |> Option.defaultValue ""

        let envPathSep = if isWindows then ";" else ":"

        let pathEntries (value: string) =
            value.Split(envPathSep, StringSplitOptions.RemoveEmptyEntries)
            |> Seq.filter (fun p -> not (String.IsNullOrWhiteSpace p) && not (p.Contains ' '))

        let clearPath = pathEntries origPath |> String.concat envPathSep

        startInfo.UseShellExecute <- false
        startInfo.Environment.["PATH"] <- clearPath

        let nameComparison =
            if isWindows then
                StringComparison.OrdinalIgnoreCase
            else
                StringComparison.Ordinal

        for name, value in extraEnvVars |> Option.defaultValue Seq.empty do
            if String.Equals(name, "PATH", nameComparison) then
                startInfo.Environment.["PATH"] <-
                    Seq.append (pathEntries value) (pathEntries startInfo.Environment.["PATH"])
                    |> String.concat envPathSep
            else
                startInfo.Environment.[name] <- value

        use child = new Process(StartInfo = startInfo)

        if not (child.Start()) then
            failwithf "Failed to start process: %s" exe


        if not (child.WaitForExit processTimeoutMs) then
            child.Kill(true)
            failwithf "Process timed out: %s" exe

        if child.ExitCode <> 0 then
            failwithf "Process exited with code %d: %s\n" child.ExitCode exe

module Build =
    open System
    open System.Runtime.InteropServices

    let private outputDirectory runtime =
        IO.Path.Combine(rootDir, "artifacts", runtime)

    let private reportExecutable runtime =
        let fileName = if runtime = "win-x64" then "test-arm-aot.exe" else "test-arm-aot"
        let executablePath = IO.Path.Combine(outputDirectory runtime, fileName)
        Console.WriteLine($"Published executable: {executablePath}")

    let private buildLocal runtime =
        let zig =
            match ToolDiscovery.findZig () with
            | Some tool -> tool
            | None ->
                eprintfn "Zig not found. Please install Zig or set ZIG_BIN environment variable."
                failwith "Zig not found."

        let llvmObjcopy =
            match ToolDiscovery.findLlvmObjcopy () with
            | Some tool -> tool
            | None ->
                eprintfn "llvm-objcopy not found. Please install LLVM or ensure it's in your PATH."
                failwith "llvm-objcopy not found."

        let extraPath =
            zig.BinDirectory + string IO.Path.PathSeparator + llvmObjcopy.BinDirectory
        // Native AOT probes ObjCopyName with `where /Q` on Windows, which
        // rejects drive-qualified paths. Its directory is already on PATH.
        // Keep the full path on Unix, where `command -v` accepts it.
        let objCopyName =
            if OperatingSystem.IsWindows() then
                IO.Path.GetFileName llvmObjcopy.Executable
            else
                llvmObjcopy.Executable

        printfn "Building the project for %s..." runtime

        RunCmd.run
            "dotnet"
            [
                "publish"
                IO.Path.Combine(rootDir, "test-arm-aot", "test-arm-aot.fsproj")
                "-c"
                "Release"
                "-r"
                runtime
                "--artifacts-path"
                // Keep host-specific NuGet paths out of the editor's obj directory.
                IO.Path.Combine(rootDir, "artifacts", "build", RuntimeInformation.RuntimeIdentifier, runtime)
                "--output"
                outputDirectory runtime
                "-p:PublishAot=True"
                "-p:PublishTrimmed=True"
                "-p:PublishSingleFile=True"
                "-p:InvariantGlobalization=True"
                "-p:SatelliteResourceLanguages=en"
                "-p:OptimizationPreference=Size"
                "-p:ObjCopyName=" + objCopyName
            ]
            (Some [ ("PATH", extraPath); ("ZIG_BIN", zig.Executable) ])

        reportExecutable runtime

    let build () =
        let runtimeAliases = [ "-r"; "--runtime" ]

        let runtime =
            match Args.getArgValue runtimeAliases with
            | Some value when not (String.IsNullOrWhiteSpace value) && not (value.StartsWith "-") -> value
            | None when not (Args.containsArg runtimeAliases) -> "linux-arm"
            | _ -> failwith "Option -r/--runtime requires a runtime identifier, for example linux-arm64."

        let wslDistribution =
            match Args.getArgValue [ "--wsl" ] with
            | Some value when not (String.IsNullOrWhiteSpace value) && not (value.StartsWith "-") -> Some value
            | None when not (Args.containsArg [ "--wsl" ]) -> None
            | _ -> failwith "Option --wsl requires a WSL distribution name, for example Ubuntu."

        match wslDistribution with
        | None -> buildLocal runtime
        | Some _ when not (OperatingSystem.IsWindows()) ->
            failwith "Option --wsl is only supported when launching the build from Windows."
        | Some distribution ->
            printfn "Building in WSL distribution %s..." distribution
            // WSL accepts an absolute Windows path for --cd and translates it.
            // Omit --wsl in the child so it builds locally with the Linux tools.
            RunCmd.run
                "wsl.exe"
                [
                    "--distribution"
                    distribution
                    "--cd"
                    rootDir
                    "--exec"
                    "dotnet"
                    "fsi"
                    "--exec"
                    "make.fsx"
                    "--"
                    "build"
                    "--runtime"
                    runtime
                ]
                None

let usage () =
    printfn
        """Usage:
  make.bat <subcommand> [options]
  ./make.sh <subcommand> [options]
  dotnet fsi --exec make.fsx -- <subcommand> [options]

Subcommands:
  tools        Find Zig and llvm-objcopy (including llvm-objcopy-XX) and print their versions and paths.
  build        Build the project for the specified target platform.

Options:
  -h, --help          Show this help.
  -r, --runtime RID   Target runtime for build (default: linux-arm).
  --wsl DISTRO        Run build in the named WSL distribution (Windows only).

Environment:
  ZIG_BIN      Optional path to a Zig executable; a valid binary takes priority.
"""

let main () =
    if Args.helpRequested () then
        usage ()
    else
        match Args.subcommand () with
        | None -> usage ()
        | Some _ when Args.hasSubcommand "tools" -> ToolDiscovery.printTools ()
        | Some _ when Args.hasSubcommand "build" -> Build.build ()
        | Some subcommand ->
            eprintfn "Unknown subcommand: %s" subcommand
            usage ()

if IsMain.isEntryScript (System.IO.Path.Combine [| __SOURCE_DIRECTORY__; __SOURCE_FILE__ |]) then
    main ()
