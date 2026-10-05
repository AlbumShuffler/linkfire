module ConsoleLoggerTests

open System
open System.IO
open System.Text.Json
open FsUnit.Xunit
open Xunit
open KassettenWechsler.Linkfire
open Ports

/// Emits three events at Debug, Info and Warning through a logger built at minLevel, and returns the event names written to stdout.
let private eventsWrittenAt (minLevel: Level) : string list =
    let previous = Console.Out
    use writer = new StringWriter()
    try
        Console.SetOut writer
        let logger = Adapters.ConsoleLogger.create minLevel
        logger.Emit Debug "debug.event" []
        logger.Emit Info "info.event" []
        logger.Emit Warning "warning.event" []
    finally
        Console.SetOut previous

    writer.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
    |> Array.map (fun line ->
        use doc = JsonDocument.Parse line
        doc.RootElement.GetProperty("event").GetString())
    |> List.ofArray

[<Fact>]
let ``info level drops debug events`` () =
    eventsWrittenAt Info |> should equal [ "info.event"; "warning.event" ]

[<Fact>]
let ``warning level drops debug and info events`` () =
    eventsWrittenAt Warning |> should equal [ "warning.event" ]

[<Fact>]
let ``debug level keeps every event`` () =
    eventsWrittenAt Debug |> should equal [ "debug.event"; "info.event"; "warning.event" ]
