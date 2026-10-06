module Core.Reconcile

open KassettenWechsler.Linkfire

type MergeCase =
    | Inserted
    | Deleted
    | ResetForReresolution
    | SwitchedToDirect
    | SwitchedToLinkfire
    | DirectUpdated
    | MetadataUpdated
    | Unchanged

type Reconciliation = { Records: Record list; Cases: Map<MergeCase, int>; Decisions: (int * MergeCase) list }

let allCases =
    [ Inserted; Deleted; ResetForReresolution; SwitchedToDirect; SwitchedToLinkfire; DirectUpdated; MetadataUpdated; Unchanged ]

let private providersOf (c: CandidateRecord) : ProviderLinks =
    if c.LinkfireUrl.IsSome then
        { ProviderLinks.SpotifyUrl = None; ProviderLinks.AppleMusicUrl = None; ProviderLinks.AmazonMusicUrl = None; ProviderLinks.DeezerUrl = None; ProviderLinks.YoutubeMusicUrl = None; ProviderLinks.YoutubeListId = None }
    else
        { ProviderLinks.SpotifyUrl = c.SpotifyUrl; ProviderLinks.AppleMusicUrl = c.AppleMusicUrl; ProviderLinks.AmazonMusicUrl = c.AmazonMusicUrl; ProviderLinks.DeezerUrl = c.DeezerUrl; ProviderLinks.YoutubeMusicUrl = c.YoutubeMusicUrl; ProviderLinks.YoutubeListId = c.YoutubeListId }

let private withProviders (links: ProviderLinks) (r: Record) : Record =
    { r with SpotifyUrl = links.SpotifyUrl; AppleMusicUrl = links.AppleMusicUrl; AmazonMusicUrl = links.AmazonMusicUrl; DeezerUrl = links.DeezerUrl; YoutubeMusicUrl = links.YoutubeMusicUrl; YoutubeListId = links.YoutubeListId }

let private fromCandidate (c: CandidateRecord) : Record =
    let links = providersOf c
    { Number = c.Number
      Title = c.Title
      Description = c.Description
      LinkfireUrl = c.LinkfireUrl
      SpotifyUrl = links.SpotifyUrl
      AppleMusicUrl = links.AppleMusicUrl
      AmazonMusicUrl = links.AmazonMusicUrl
      DeezerUrl = links.DeezerUrl
      YoutubeMusicUrl = links.YoutubeMusicUrl
      YoutubeListId = links.YoutubeListId
      LastChecked = None }

let private providersDiffer (e: Record) (c: CandidateRecord) : bool =
    e.SpotifyUrl <> c.SpotifyUrl
    || e.AppleMusicUrl <> c.AppleMusicUrl
    || e.AmazonMusicUrl <> c.AmazonMusicUrl
    || e.DeezerUrl <> c.DeezerUrl
    || e.YoutubeMusicUrl <> c.YoutubeMusicUrl
    || e.YoutubeListId <> c.YoutubeListId

let private metadataDiffers (e: Record) (c: CandidateRecord) : bool =
    e.Title <> c.Title || e.Description <> c.Description

/// First matching row of the precedence table in implementation_architecture.md §9 decides the case.
let reconcileOne (existing: Record option) (candidate: CandidateRecord option) : MergeCase * Record option =
    match existing, candidate with
    | None, None -> Unchanged, None
    | None, Some c -> Inserted, Some (fromCandidate c)
    | Some _, None -> Deleted, None
    | Some e, Some c ->
        let withMetadata (r: Record) = { r with Title = c.Title; Description = c.Description }
        match e.LinkfireUrl, c.LinkfireUrl with
        | Some a, Some b when a <> b ->
            let reset =
                { e with
                    LinkfireUrl = Some b
                    SpotifyUrl = None
                    AppleMusicUrl = None
                    AmazonMusicUrl = None
                    DeezerUrl = None
                    YoutubeMusicUrl = None
                    YoutubeListId = None
                    LastChecked = None }
            ResetForReresolution, Some (withMetadata reset)
        | Some _, None ->
            SwitchedToDirect, Some (fromCandidate c)
        | None, Some _ ->
            SwitchedToLinkfire, Some { fromCandidate c with LastChecked = None }
        | None, None when providersDiffer e c ->
            DirectUpdated, Some (withMetadata (withProviders (providersOf c) e))
        | _ when metadataDiffers e c ->
            MetadataUpdated, Some (withMetadata e)
        | _ ->
            Unchanged, Some e

/// Union of the two key sets, one decision per number, deletions dropped, output sorted by Number.
let reconcile (existing: Record list) (candidates: CandidateRecord list) : Reconciliation =
    let existingByNumber = existing |> List.map (fun r -> r.Number, r) |> Map.ofList
    let candidatesByNumber = candidates |> List.map (fun c -> c.Number, c) |> Map.ofList
    let numbers =
        Seq.append (Map.keys existingByNumber) (Map.keys candidatesByNumber)
        |> Set.ofSeq
    let decisions =
        numbers
        |> Seq.map (fun n -> n, reconcileOne (Map.tryFind n existingByNumber) (Map.tryFind n candidatesByNumber))
        |> List.ofSeq
    let records = decisions |> List.choose (fun (_, (_, record)) -> record) |> List.sortBy _.Number
    let counts = decisions |> List.countBy (fun (_, (case, _)) -> case) |> Map.ofList
    let cases = allCases |> List.map (fun c -> c, defaultArg (Map.tryFind c counts) 0) |> Map.ofList
    let perNumber = decisions |> List.map (fun (n, (case, _)) -> n, case)
    { Records = records; Cases = cases; Decisions = perNumber }
