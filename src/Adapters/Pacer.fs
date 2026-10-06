module Adapters.Pacer

open System.Threading.Tasks

/// Gates every external request of one run. Waits before each request except the first.
type Pacer = { Pace : unit -> Task }

/// The delay is a parameter so tests can observe the pauses without waiting.
let createWith (delay: int -> Task) (pauseMs: int) : Pacer =
    let started = ref false
    { Pace = fun () ->
        (task {
            if started.Value then do! delay pauseMs
            started.Value <- true
         }) :> Task }

let create (pauseMs: int) : Pacer = createWith (fun ms -> Task.Delay ms) pauseMs
