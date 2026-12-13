module OutcomeTests

open FsUnit.Xunit
open Xunit
open KassettenWechsler.Linkfire
open Ports
open Outcome

[<Fact>]
let ``exit codes follow the run outcome table`` () =
    exitCode (Pushed "c") |> should equal 0
    exitCode CleanNoOp |> should equal 0
    exitCode (InfraFailure "boom") |> should equal 1
    exitCode (StoppedPushed ("c", Timeout "goto failed")) |> should equal 2
    exitCode (StoppedFirst (Blocked 429)) |> should equal 3

[<Fact>]
let ``store errors are described without bodies or tokens`` () =
    storeErrorText ShaConflict |> should equal "records file changed since it was read"
    storeErrorText (Network "HTTP 500") |> should equal "GitHub request failed: HTTP 500"

[<Fact>]
let ``only failures with a cause have a detail`` () =
    resolveErrorDetail (Timeout "wait for selector failed") |> should equal (Some "wait for selector failed")
    resolveErrorDetail (Extraction "no services rendered") |> should equal (Some "no services rendered")
    resolveErrorDetail (Blocked 403) |> should equal None

[<Fact>]
let ``resolve errors carry their status only`` () =
    resolveErrorStatus (Blocked 403) |> should equal (Some 403)
    resolveErrorStatus (Timeout "goto failed") |> should equal None
    resolveErrorKind (Extraction "no services rendered") |> should equal "extraction"

[<Fact>]
let ``only 404 and 410 are gone statuses`` () =
    [ 404; 410 ] |> List.forall isGoneStatus |> should equal true
    [ 200; 400; 401; 403; 405; 409; 429; 451; 500 ] |> List.exists isGoneStatus |> should equal false

[<Fact>]
let ``http error statuses map to blocked, server and client errors and lower statuses to none`` () =
    for status in [ 401; 403; 429 ] do
        Expect.equal (Some (Blocked status)) (statusError status)
    for status in [ 500; 502; 503; 599 ] do
        Expect.equal (Some (ServerError status)) (statusError status)
    for status in [ 400; 404; 405; 418; 499 ] do
        Expect.equal (Some (ClientError status)) (statusError status)
    for status in [ 100; 200; 204; 301; 304; 399 ] do
        Expect.equal None (statusError status)
