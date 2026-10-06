module LinkfireBrowserTests

open FsUnit.Xunit
open Xunit
open KassettenWechsler.Linkfire
open Ports

let private silent : Logger = { Emit = fun _ _ _ -> () }

[<Fact>]
let ``failed chromium install yields BrowserUnavailable with the exit code and no browser launch`` () =
    task {
        let session = new Adapters.LinkfireBrowser.Session(Adapters.Pacer.create 0, silent, (fun () -> 3))
        let! result = session.Resolver.Resolve 1 "https://linkfire.com/1"
        match result with
        | Error (BrowserUnavailable detail) -> detail |> should haveSubstring "exited with code 3"
        | other -> failwith $"expected BrowserUnavailable, got %A{other}"
    }

[<Fact>]
let ``throwing chromium install yields BrowserUnavailable with the exception message`` () =
    task {
        let session = new Adapters.LinkfireBrowser.Session(Adapters.Pacer.create 0, silent, (fun () -> failwith "download refused"))
        let! result = session.Resolver.Resolve 1 "https://linkfire.com/1"
        match result with
        | Error (BrowserUnavailable detail) -> detail |> should haveSubstring "download refused"
        | other -> failwith $"expected BrowserUnavailable, got %A{other}"
    }
