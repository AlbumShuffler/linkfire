namespace KassettenWechsler.Linkfire

open System

type ProviderLinks = {
    SpotifyUrl     : string option
    AppleMusicUrl  : string option
    AmazonMusicUrl : string option
    DeezerUrl      : string option
    YoutubeMusicUrl : string option
    YoutubeListId   : string option
}

/// Stored record. Primary key: Number (unique). Sourced state is derived: LinkfireUrl.IsSome.
type Record = {
    Number         : int
    Title          : string
    Description    : string
    LinkfireUrl    : string option
    SpotifyUrl     : string option
    AppleMusicUrl  : string option
    AmazonMusicUrl : string option
    DeezerUrl      : string option
    YoutubeMusicUrl : string option
    YoutubeListId  : string option
    LastChecked    : DateTimeOffset option
}

/// An entry as scraped from the catalogue site, before it is merged with the stored records.
type CandidateRecord = {
    Number: int
    Title: string
    Description: string
    LinkfireUrl: string option
    SpotifyUrl: string option
    AppleMusicUrl: string option
    AmazonMusicUrl: string option
    DeezerUrl: string option
    YoutubeMusicUrl: string option
    YoutubeListId: string option
}
