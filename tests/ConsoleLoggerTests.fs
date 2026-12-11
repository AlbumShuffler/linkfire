module ConsoleLoggerTests

open System
open System.Globalization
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
        doc.RootElement.GetProperty(Log.Field.Event).GetString())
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

[<Fact>]
let ``each line starts with ts, level and event followed by the fields`` () =
    let previous = Console.Out
    use writer = new StringWriter()
    let before = DateTimeOffset.UtcNow
    try
        Console.SetOut writer
        let logger = Adapters.ConsoleLogger.create Debug
        logger.Emit Warning Log.Event.RunStart [ Log.Field.Command, S "discover" ]
    finally
        Console.SetOut previous
    let after = DateTimeOffset.UtcNow

    use doc = JsonDocument.Parse(writer.ToString().Trim())
    let root = doc.RootElement
    root.EnumerateObject() |> Seq.map _.Name |> List.ofSeq
    |> should equal [ Log.Field.Ts; Log.Field.Level; Log.Field.Event; Log.Field.Command ]
    root.GetProperty(Log.Field.Level).GetString() |> should equal "warning"
    root.GetProperty(Log.Field.Event).GetString() |> should equal "run.start"
    root.GetProperty(Log.Field.Command).GetString() |> should equal "discover"
    let ts = root.GetProperty(Log.Field.Ts).GetString()
    let parsed, at = DateTimeOffset.TryParseExact(ts, Log.timestampFormat, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal ||| DateTimeStyles.AdjustToUniversal)
    parsed |> should equal true
    ts |> should haveLength 20
    ts.EndsWith 'Z' |> should equal true
    (at >= before.AddSeconds -1.0 && at <= after) |> should equal true
