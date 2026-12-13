module LinkfireBrowserTests

open FsUnit.Xunit
open Xunit
open KassettenWechsler.Linkfire
open Ports

let private silent : Logger = { Emit = fun _ _ _ -> () }

let private requested = "https://tkkg.lnk.to/241"

let private outcome (finalUrl: string) (status: int) : Result<LinkfirePage, ResolveError> option =
    Adapters.LinkfireBrowser.statusOutcome requested finalUrl status

[<Fact>]
let ``a 404 or 410 from the requested host is a gone page, also after a redirect on that host`` () =
    outcome requested 404 |> should equal (Some (Ok (PageGone 404) : Result<LinkfirePage, ResolveError>))
    outcome requested 410 |> should equal (Some (Ok (PageGone 410) : Result<LinkfirePage, ResolveError>))
    outcome "https://tkkg.lnk.to/other-path" 404 |> should equal (Some (Ok (PageGone 404) : Result<LinkfirePage, ResolveError>))

[<Fact>]
let ``the host comparison ignores case`` () =
    Adapters.LinkfireBrowser.statusOutcome "https://TKKG.lnk.to/-999XX-doesnotexist" "https://tkkg.LNK.to/-999XX-doesnotexist" 404
    |> should equal (Some (Ok (PageGone 404) : Result<LinkfirePage, ResolveError>))

[<Fact>]
let ``a 404 or 410 from another host after a redirect is a client error that stops the run`` () =
    for status in [ 404; 410 ] do
        outcome "https://waf.example.com/blocked" status |> should equal (Some (Error (ClientError status) : Result<LinkfirePage, ResolveError>))
    outcome "not a url" 404 |> should equal (Some (Error (ClientError 404) : Result<LinkfirePage, ResolveError>))

[<Fact>]
let ``other error statuses stop whatever the host, and a success reads the page`` () =
    for status, error in [ 400, ClientError 400; 405, ClientError 405; 403, Blocked 403; 429, Blocked 429; 500, ServerError 500 ] do
        outcome requested status |> should equal (Some (Error error : Result<LinkfirePage, ResolveError>))
        outcome "https://waf.example.com/blocked" status |> should equal (Some (Error error : Result<LinkfirePage, ResolveError>))
    for status in [ 200; 204; 304 ] do
        outcome requested status |> should equal (None : Result<LinkfirePage, ResolveError> option)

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
