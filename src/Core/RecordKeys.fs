namespace KassettenWechsler.Linkfire

/// Stored JSON keys of the record fields outside the provider table (Core.Providers.Keys has those).
/// Literals, so RecordDto attributes can use them.
module RecordKeys =
    [<Literal>]
    let Number = "number"

    [<Literal>]
    let Title = "title"

    [<Literal>]
    let Description = "description"

    [<Literal>]
    let LinkfireUrl = "linkfire_url"

    [<Literal>]
    let LastChecked = "last_checked"
