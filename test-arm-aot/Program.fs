open System
open FSharpPlus

module AppResult =
    [<Literal>]
    let Success = 0

    [<Literal>]
    let Failure = 1

let inline pr (s: string) = Console.Write s

let inline prn (s: string) = Console.WriteLine s

[<EntryPoint>]
let main _argv =
    prn $"Running on .NET {System.Environment.Version.ToString()}"

    if IO.File.Exists "/proc/cpuinfo" then
        "/proc/cpuinfo"
        |> IO.File.ReadAllText
        |> String.split [ "\n" ]
        |> Seq.filter (fun x -> x.Contains "model name")
        |> Seq.head
        |> String.split [ ":" ]
        |> Seq.item 1
        |> fun s -> prn $"CPU: {s}"
    else
        prn "Hello World from F#!"

    AppResult.Success // return an integer exit code
