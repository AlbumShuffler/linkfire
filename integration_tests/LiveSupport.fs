module IntegrationTests.LiveSupport

open System
open System.Threading.Tasks
open Xunit

[<assembly: CollectionBehavior(DisableTestParallelization = true)>]
do ()

let private gateVariable = "LINKFIRE_LIVE_TESTS"

/// Fails (never skips) unless LINKFIRE_LIVE_TESTS=1. Call first in every live test.
let requireLive () : unit =
    if Environment.GetEnvironmentVariable gateVariable <> "1" then
        failwith $"set %s{gateVariable}=1 to run live tests"

/// Waits for the work up to `milliseconds`. The work is not cancelled; the test fails and the run moves on.
let within (milliseconds: int) (label: string) (work: Task<'a>) : Task<'a> =
    task {
        let! finished = Task.WhenAny(work, Task.Delay milliseconds)
        if obj.ReferenceEquals(finished, work) then return! work
        else return failwith $"%s{label} did not finish within %i{milliseconds / 1000} s"
    }
