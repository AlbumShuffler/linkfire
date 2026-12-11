module ReconcileTests

open System
open FsUnit.Xunit
open Xunit
open KassettenWechsler.Linkfire
open Core.Reconcile

let private stamp = DateTimeOffset(2026, 8, 1, 10, 15, 30, TimeSpan.Zero)

let private direct (number: int) (title: string) (spotify: string option) : CandidateRecord =
    { Number = number
      Title = title
      Description = "Text"
      LinkfireUrl = None
      Links = { SpotifyUrl = spotify; AppleMusicUrl = None; AmazonMusicUrl = None; DeezerUrl = None; YouTube = None } }

let private viaLinkfire (number: int) (title: string) (url: string) : CandidateRecord =
    { Number = number
      Title = title
      Description = "Text"
      LinkfireUrl = Some url
      Links = { SpotifyUrl = None; AppleMusicUrl = None; AmazonMusicUrl = None; DeezerUrl = None; YouTube = None } }

let private storedDirect (number: int) (title: string) (spotify: string option) : Record =
    { Number = number
      Title = title
      Description = "Text"
      LinkfireUrl = None
      Links = { SpotifyUrl = spotify; AppleMusicUrl = None; AmazonMusicUrl = None; DeezerUrl = None; YouTube = None }
      LastChecked = None }

let private storedLinkfire (number: int) (title: string) (url: string) (spotify: string option) : Record =
    { Number = number
      Title = title
      Description = "Text"
      LinkfireUrl = Some url
      Links = { SpotifyUrl = spotify; AppleMusicUrl = Some "https://music.apple.com/de/album/resolved"; AmazonMusicUrl = None; DeezerUrl = None; YouTube = None }
      LastChecked = Some stamp }

let private spotifyS1 = "https://open.spotify.com/album/s1"
let private spotifyS2 = "https://open.spotify.com/album/s2"

let private resultOf (existing: Record option) (candidate: CandidateRecord option) : MergeCase * Record =
    match reconcileOne existing candidate with
    | case, Some record -> case, record
    | case, None -> failwith $"expected a record for %A{case}"

[<Fact>]
let ``inserted: a new direct candidate is written without a timestamp`` () =
    let case, record = resultOf None (Some (direct 1 "Neu" (Some spotifyS1)))

    case |> should equal Inserted
    record |> should equal (storedDirect 1 "Neu" (Some spotifyS1))

[<Fact>]
let ``deleted: a stored number absent from the scrape is removed`` () =
    Expect.equal (Deleted, None) (reconcileOne (Some (storedDirect 1 "Alt" None)) None)

[<Fact>]
let ``reset for re-resolution: a changed linkfire url clears links and timestamp`` () =
    let case, record = resultOf (Some (storedLinkfire 1 "Titel" "https://linkfire.com/a" (Some spotifyS1))) (Some (viaLinkfire 1 "Titel" "https://linkfire.com/b"))

    case |> should equal ResetForReresolution
    record.LinkfireUrl |> should equal (Some "https://linkfire.com/b")
    record.Links.SpotifyUrl |> should equal None
    record.Links.AppleMusicUrl |> should equal None
    record.LastChecked |> should equal None

[<Fact>]
let ``reset for re-resolution takes precedence over a metadata change`` () =
    let case, record = resultOf (Some (storedLinkfire 1 "Alt" "https://linkfire.com/a" None)) (Some (viaLinkfire 1 "Neu" "https://linkfire.com/b"))

    case |> should equal ResetForReresolution
    record.Title |> should equal "Neu"

[<Fact>]
let ``switched to direct: the candidate's direct links replace the linkfire source`` () =
    let case, record = resultOf (Some (storedLinkfire 1 "Titel" "https://linkfire.com/a" (Some spotifyS1))) (Some (direct 1 "Titel" (Some spotifyS2)))

    case |> should equal SwitchedToDirect
    record.LinkfireUrl |> should equal None
    record.Links.SpotifyUrl |> should equal (Some spotifyS2)
    record.Links.AppleMusicUrl |> should equal None
    record.LastChecked |> should equal None

[<Fact>]
let ``switched to linkfire: stale direct links are cleared`` () =
    let case, record = resultOf (Some (storedDirect 1 "Titel" (Some spotifyS1))) (Some (viaLinkfire 1 "Titel" "https://linkfire.com/a"))

    case |> should equal SwitchedToLinkfire
    record.LinkfireUrl |> should equal (Some "https://linkfire.com/a")
    record.Links.SpotifyUrl |> should equal None
    record.LastChecked |> should equal None

[<Fact>]
let ``direct updated: changed provider links are overwritten`` () =
    let case, record = resultOf (Some (storedDirect 1 "Titel" (Some spotifyS1))) (Some (direct 1 "Titel" (Some spotifyS2)))

    case |> should equal DirectUpdated
    record.Links.SpotifyUrl |> should equal (Some spotifyS2)

[<Fact>]
let ``metadata updated: linkfire-sourced record keeps its links and timestamp`` () =
    let existing = storedLinkfire 1 "Alt" "https://linkfire.com/a" (Some spotifyS1)

    let case, record = resultOf (Some existing) (Some (viaLinkfire 1 "Neu" "https://linkfire.com/a"))

    case |> should equal MetadataUpdated
    record.Title |> should equal "Neu"
    record.Links.SpotifyUrl |> should equal (Some spotifyS1)
    record.Links.AppleMusicUrl |> should equal (Some "https://music.apple.com/de/album/resolved")
    record.LastChecked |> should equal (Some stamp)

[<Fact>]
let ``unchanged: identical stored and scraped data are kept as they are`` () =
    let existing = storedLinkfire 1 "Titel" "https://linkfire.com/a" (Some spotifyS1)

    Expect.equal (Unchanged, Some existing) (reconcileOne (Some existing) (Some (viaLinkfire 1 "Titel" "https://linkfire.com/a")))

[<Fact>]
let ``reconcile sorts by number, drops deletions and counts every case`` () =
    let existing = [ storedDirect 3 "Weg" None; storedDirect 1 "Titel" None ]
    let candidates = [ direct 2 "Neu" (Some spotifyS1); direct 1 "Titel" (Some spotifyS2) ]

    let result = reconcile existing candidates

    result.Records |> List.map _.Number |> should equal [ 1; 2 ]
    result.Records.Head.Links.SpotifyUrl |> should equal (Some spotifyS2)
    result.Cases |> Map.count |> should equal 8
    result.Cases.[Inserted] |> should equal 1
    result.Cases.[Deleted] |> should equal 1
    result.Cases.[DirectUpdated] |> should equal 1
    result.Cases.[Unchanged] |> should equal 0
    result.Cases.[MetadataUpdated] |> should equal 0

[<Fact>]
let ``reconcile reports one decision per number, in number order`` () =
    let existing = [ storedDirect 3 "Weg" None; storedDirect 1 "Titel" None ]
    let candidates = [ direct 2 "Neu" (Some spotifyS1); direct 1 "Titel" (Some spotifyS2) ]

    let result = reconcile existing candidates

    result.Decisions |> should equal [ 1, DirectUpdated; 2, Inserted; 3, Deleted ]


[<Fact>]
let ``reset for re-resolution clears the youtube field with the other provider fields`` () =
    let stored = { storedLinkfire 1 "Titel" "https://linkfire.com/old" (Some spotifyS1) with Links.YouTube = Some { Url = "https://music.youtube.com/browse/MPREb_old"; ListId = Some "OLAK5uy_old" } }
    let case, record = resultOf (Some stored) (Some (viaLinkfire 1 "Titel" "https://linkfire.com/new"))
    case |> should equal ResetForReresolution
    record.Links.YouTube |> Option.map _.Url |> should equal None
    record.Links.YouTube |> Option.bind _.ListId |> should equal None

[<Fact>]
let ``direct updated compares and overwrites the youtube field`` () =
    let stored = { storedDirect 1 "Titel" None with Links.YouTube = Some { Url = "https://music.youtube.com/browse/MPREb_old"; ListId = None } }
    let candidate = { direct 1 "Titel" None with Links.YouTube = Some { Url = "https://music.youtube.com/browse/MPREb_new"; ListId = None } }
    let case, record = resultOf (Some stored) (Some candidate)
    case |> should equal DirectUpdated
    record.Links.YouTube |> Option.map _.Url |> should equal (Some "https://music.youtube.com/browse/MPREb_new")

[<Fact>]
let ``direct updated compares the youtube list id and overwrites it when only the list id changed`` () =
    let url = "https://music.youtube.com/browse/MPREb_same"
    let stored = { storedDirect 1 "Titel" None with Links.YouTube = Some { Url = url; ListId = Some "OLAK5uy_old" } }
    let candidate = { direct 1 "Titel" None with Links.YouTube = Some { Url = url; ListId = Some "OLAK5uy_new" } }
    let case, record = resultOf (Some stored) (Some candidate)
    case |> should equal DirectUpdated
    record.Links.YouTube |> Option.bind _.ListId |> should equal (Some "OLAK5uy_new")

[<Fact>]
let ``metadata update keeps the youtube url and its list id`` () =
    let url = "https://music.youtube.com/browse/MPREb_keep"
    let stored = { storedLinkfire 1 "Alt" "https://linkfire.com/a" (Some spotifyS1) with Links.YouTube = Some { Url = url; ListId = Some "OLAK5uy_keep" } }
    let candidate = viaLinkfire 1 "Neu" "https://linkfire.com/a"
    let case, record = resultOf (Some stored) (Some candidate)
    case |> should equal MetadataUpdated
    record.Links.YouTube |> Option.map _.Url |> should equal (Some url)
    record.Links.YouTube |> Option.bind _.ListId |> should equal (Some "OLAK5uy_keep")
