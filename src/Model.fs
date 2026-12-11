namespace KassettenWechsler.Linkfire

open System

/// The YouTube Music slot. Url holds the classified link until Pipelines.YouTubeStep.derive replaces it with the browse
/// form; ListId is the album list id (OLAK5uy_...) the browse URL was derived from (ADR-55).
type YouTubeLink = { Url: string; ListId: string option }

type ProviderLinks = {
    SpotifyUrl     : string option
    AppleMusicUrl  : string option
    AmazonMusicUrl : string option
    DeezerUrl      : string option
    YouTube        : YouTubeLink option
}

/// Stored record. Primary key: Number (unique). Sourced state is derived: LinkfireUrl.IsSome.
type Record = {
    Number         : int
    Title          : string
    Description    : string
    LinkfireUrl    : string option
    Links          : ProviderLinks
    LastChecked    : DateTimeOffset option
}

/// An entry as scraped from the catalogue site, before it is merged with the stored records.
type CandidateRecord = {
    Number: int
    Title: string
    Description: string
    LinkfireUrl: string option
    Links: ProviderLinks
}
