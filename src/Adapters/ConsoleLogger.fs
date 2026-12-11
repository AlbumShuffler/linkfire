module Adapters.ConsoleLogger

open System
open System.Globalization
open System.Text.Encodings.Web
open System.Text.Json
open System.Text.Json.Nodes
open Ports

let private rank (level: Level) : int =
    match level with
    | Debug -> 0
    | Info -> 1
    | Warning -> 2

let private options =
    let o = JsonSerializerOptions()
    o.Encoder <- JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    o

let private toNode (value: LogValue) : JsonNode =
    match value with
    | S text -> JsonValue.Create text :> JsonNode
    | I number -> JsonValue.Create number :> JsonNode
    | B flag -> JsonValue.Create flag :> JsonNode
    | Null -> null

/// One JSON object per line on stdout. Events below minLevel are dropped.
let create (minLevel: Level) : Logger =
    let emit (level: Level) (event: string) (fields: (string * LogValue) list) =
        if rank level >= rank minLevel then
            let line = JsonObject()
            line.[Log.Field.Ts] <- JsonValue.Create (DateTimeOffset.UtcNow.ToString(Log.timestampFormat, CultureInfo.InvariantCulture)) :> JsonNode
            line.[Log.Field.Level] <- JsonValue.Create (Log.levelName level) :> JsonNode
            line.[Log.Field.Event] <- JsonValue.Create event :> JsonNode
            for (key, value) in fields do
                line.[key] <- toNode value
            Console.Out.WriteLine(line.ToJsonString options)
    { Emit = emit }
