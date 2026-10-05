module Adapters.TkkgHttp

open System.Net.Http
open System.Threading.Tasks
open Ports

/// No retries: a failed page fails the crawl, and the weekly scheduler re-runs the whole command.
let fetchPage (client: HttpClient) : CatalogueFetch =
    fun index ->
        task {
            try
                let! html = client.GetStringAsync (Catalogue.TkkgCatalogue.pageUrl index)
                return Ok html
            with ex ->
                let status =
                    match ex with
                    | :? HttpRequestException as httpEx when httpEx.StatusCode.HasValue -> $" (HTTP %i{int httpEx.StatusCode.Value})"
                    | _ -> ""
                return Error $"download failed%s{status} (%s{ex.GetType().Name})"
        }
