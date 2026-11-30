
module IsMain = 
    open System
    open System.IO

    let fullPath (path: string) =
        try
            Path.GetFullPath path
        with _ ->
            $"Invalid path: {path}"

    let isEntryScript thisFile =

        let entryFile =
            let argv = fsi.CommandLineArgs

            if argv.Length > 0 then fullPath argv.[0] else ""

        not (String.IsNullOrWhiteSpace thisFile)
        && not (String.IsNullOrWhiteSpace entryFile)
        && String.Equals(thisFile, entryFile, StringComparison.OrdinalIgnoreCase)

[<Literal>]
let rootDir = __SOURCE_DIRECTORY__

module Args = 

    open System

    let subcommand () =
        let argv = fsi.CommandLineArgs
        if argv.Length > 1 then Some argv.[1] else None
    let hasSubcommand (sub: string) =
        match subcommand () with
        | Some s when String.Equals(s, sub, StringComparison.OrdinalIgnoreCase) -> true
        | _ -> false

let main () = 
    printfn "Running build.fsx from %s" rootDir
    match Args.subcommand () with
    | None -> 
        printfn "No subcommand provided. Available subcommands: build, clean, test"
    | _ -> 
        printfn "Subcommand: %A" (Args.subcommand ())

if IsMain.isEntryScript (System.IO.Path.Combine [| __SOURCE_DIRECTORY__; __SOURCE_FILE__ |]) then
    main ()