module Server

open System
open System.Security.Claims
open System.Text.Json
open System.Text.Json.Serialization
open Marten
open Dapper.FSharp.PostgreSQL
open Npgsql
open EventStore
open Projections
open VersionedProjection
open Reconciler
open Shared
open Microsoft.AspNetCore.Authentication.JwtBearer
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.Configuration
open Microsoft.Extensions.DependencyInjection
open Microsoft.IdentityModel.Tokens
open Saturn
open Giraffe

let private tenantId (context: HttpContext) =
    context.User.FindFirst(ClaimTypes.NameIdentifier).Value

let private eventStorage (context: HttpContext) =
    let store = context.GetService<IDocumentStore>()
    let dataSource = context.GetService<NpgsqlDataSource>()
    let projection = context.GetService<TodoProjection>()
    EventStorage(store, dataSource, projection.TableName)

let private forbidden =
    RequestErrors.FORBIDDEN "You don't have permission to do this"

let private canEdit = requiresRole "todo-edit" forbidden

let private canRemove = requiresRole "todo-remove" forbidden

let private notFound = RequestErrors.NOT_FOUND "Todo not found"

/// `Priority` is optional so clients that predate priorities still work: it defaults to medium.
type NewTodo =
    {
        Description: string
        Priority: string option
    }

type HistoryEntry =
    {
        At: DateTimeOffset
        Event: string
        Description: string option
    }

let private toEntry (item: TodoHistoryItem) =
    match item.Event with
    | TodoCreatedV2 data ->
        {
            At = item.At
            Event = "created"
            Description = Some data.Description
        }
    | TodoCompleted ->
        {
            At = item.At
            Event = "completed"
            Description = None
        }
    | TodoDeleted ->
        {
            At = item.At
            Event = "deleted"
            Description = None
        }

let private listTodos: HttpHandler =
    fun next context ->
        task {
            let storage = eventStorage context
            
            let status =
                context.TryGetQueryStringValue "status"
                |> Option.bind TodoStatus.tryParse
                |> Option.defaultValue Current

            let tenant = tenantId context
            let! todos = storage.GetTodos(tenant, status)
            return! json todos next context
        }

let private getTodo (id: Guid) : HttpHandler =
    fun next context ->
        task {
            let storage = eventStorage context
            let tenant = tenantId context
            let! found = storage.GetTodo(tenant, id)

            match found with
            | None -> return! notFound next context
            | Some todo -> return! json todo next context
        }

let private getHistory (id: Guid) : HttpHandler =
    fun next context ->
        task {
            let storage = eventStorage context
            let tenant = tenantId context
            let! found = storage.GetHistory(tenant, id)

            match found with
            | None -> return! notFound next context
            | Some history ->
                let entries = List.map toEntry history.Items
                return! json entries next context
        }

/// Request bodies may leave optional fields out (a client that predates a field just
/// doesn't send it). Responses are different: they always write the field, as `null`
/// when empty, which the clients rely on, so this is a separate serializer from
/// `jsonSerializer` below.
let private requestSerializer =
    let options = JsonSerializerOptions(PropertyNamingPolicy = JsonNamingPolicy.CamelCase)
    let fsharpOptions = JsonFSharpOptions.Default().WithSkippableOptionFields SkippableOptionFields.Always
    let converter = JsonFSharpConverter fsharpOptions
    options.Converters.Add converter
    Json.Serializer options :> Json.ISerializer

let parseNewTodo (json: string) : NewTodo = requestSerializer.Deserialize<NewTodo> json

/// Checks a create request. The error is the message for a 400 response.
let validate (body: NewTodo) : Result<string * Priority, string> =
    let boxed = box body
    let isMissing = isNull boxed
    let isValid = not isMissing && Todo.isValid body.Description

    if not isValid then
        Error "A description is required"
    else
        let priority =
            match body.Priority with
            | None -> Some Medium
            | Some text -> Priority.tryParse text

        match priority with
        | Some chosen -> Ok(body.Description.Trim(), chosen)
        | None -> Error "Priority must be low, medium or high"

let private createTodo: HttpHandler =
    canEdit
    >=> fun next context ->
        task {
            let! requestBody = context.ReadBodyFromRequestAsync()
            let body = parseNewTodo requestBody

            match validate body with
            | Error message -> return! RequestErrors.BAD_REQUEST message next context
            | Ok(description, priority) ->
                let storage = eventStorage context
                let tenant = tenantId context
                let id = Guid.NewGuid()

                let data =
                    {
                        Id = id
                        Description = description
                        Priority = priority
                    }

                do! storage.AddTodo(tenant, data)

                let! created = storage.GetTodo(tenant, id)

                match created with
                | None -> return! setStatusCode 500 next context
                | Some todo ->
                    let respond = setStatusCode 201 >=> json todo
                    return! respond next context
        }

let private completeTodo (id: Guid) : HttpHandler =
    canEdit
    >=> fun next context ->
        task {
            let storage = eventStorage context
            let tenant = tenantId context
            let! existing = storage.GetTodo(tenant, id)

            match existing with
            | None -> return! notFound next context
            | Some _ ->
                do! storage.CompleteTodo(tenant, id)
                let! completed = storage.GetTodo(tenant, id)

                match completed with
                | None -> return! setStatusCode 500 next context
                | Some todo -> return! json todo next context
        }

let private removeTodo (id: Guid) : HttpHandler =
    canRemove
    >=> fun next context ->
        task {
            let storage = eventStorage context
            let tenant = tenantId context
            let! existing = storage.GetTodo(tenant, id)

            match existing with
            | None -> return! notFound next context
            | Some _ ->
                do! storage.RemoveTodo(tenant, id)
                return! setStatusCode 204 next context
        }

/// All todo endpoints live under /api/todo:
///   GET    /api/todo                 list (?status=current|completed|deleted; default current)
///   POST   /api/todo                 create        { "description": "..." }
///   GET    /api/todo/{id}            one todo
///   GET    /api/todo/{id}/history    its events
///   PUT    /api/todo/{id}/complete   mark completed
///   DELETE /api/todo/{id}            mark deleted
let todoRoutes: HttpHandler =
    requiresAuthentication (challenge JwtBearerDefaults.AuthenticationScheme)
    // The list changes under the client's feet (complete, delete); never let a
    // browser answer a GET from its cache.
    >=> setHttpHeader "Cache-Control" "no-store"
    >=> subRoute
            "/api/todo"
            (choose
                [
                    GET
                    >=> choose
                            [
                                routex "/?" >=> listTodos
                                routef "/%O/history" getHistory
                                routef "/%O" getTodo
                            ]
                    POST
                    >=> routex "/?" >=> createTodo
                    PUT >=> routef "/%O/complete" completeTodo
                    DELETE >=> routef "/%O" removeTodo
                ])

// In development Vite (:8080) serves the client and proxies "/api/*" here, so only
// the API router is ever hit. In production this server also serves the built
// client (see `use_static` below): anything that isn't a static file or an API
// route falls through to index.html so Elm's path-based routing (e.g. a refresh
// on "/login") works. Unknown "/api/*" paths 404 instead of returning HTML.
let apiNotFound: HttpHandler =
    routeStartsWith "/api" >=> setStatusCode 404 >=> text "Not found"

let spaFallback: HttpHandler =
    GET
    >=> setHttpHeader "Cache-Control" "no-cache"
    >=> htmlFile "public/index.html"

let webApp =
    choose [ routeStartsWith "/api/todo" >=> todoRoutes; apiNotFound; spaFallback ]

let marten (services: IServiceCollection) =
    // Dapper.FSharp reads the `todo` table; it needs F# options mapped to nullable columns.
    OptionTypes.register ()

    services.AddSingleton<NpgsqlDataSource>(fun provider ->
        let config = provider.GetService<IConfiguration>()
        let connectionString = config.GetConnectionString "Db"
        NpgsqlDataSource.Create connectionString)
    |> ignore

    let todoProjection = TodoProjection()
    services.AddSingleton<TodoProjection> todoProjection |> ignore
    services.AddSingleton<VersionedProjection> todoProjection |> ignore

    services
        .AddMarten(fun (options: StoreOptions) ->
            let config = services.BuildServiceProvider().GetService<IConfiguration>()
            let connectionString = config.GetConnectionString "Db"

            StoreConfig.configure connectionString todoProjection options)
    |> ignore

    services.AddHostedService<ProjectionReconciler>() |> ignore

    services

let jwt (services: IServiceCollection) =
    let config = services.BuildServiceProvider().GetService<IConfiguration>()
    let validIssuer = config["Keycloak:ValidIssuer"]
    let metadata = config["Keycloak:Metadata"]

    services
        .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
        .AddJwtBearer(fun (options: JwtBearerOptions) ->
            let tokenParameters = TokenValidationParameters()

            tokenParameters.NameClaimType <- ClaimTypes.Name
            tokenParameters.RoleClaimType <- ClaimTypes.Role
            tokenParameters.ValidIssuer <- validIssuer
            tokenParameters.ValidateIssuerSigningKey <- true
            tokenParameters.ValidAudience <- "account"

            options.Audience <- "account"
            options.MetadataAddress <- metadata
            options.RequireHttpsMetadata <- false
            options.TokenValidationParameters <- tokenParameters)
    |> ignore

    services

/// The API speaks camelCase JSON, with F# options as null/absent values.
let jsonSerializer =
    let options =
        JsonSerializerOptions(PropertyNamingPolicy = JsonNamingPolicy.CamelCase)

    options.Converters.Add(JsonFSharpConverter())
    Json.Serializer(options)

let configureApp (builder: IApplicationBuilder) = builder.UseAuthentication()

let app =
    application {
        use_router webApp
        use_json_serializer jsonSerializer
        use_static "public"
        app_config configureApp
        service_config (marten >> jwt)
        memory_cache
        use_gzip
    }

[<EntryPoint>]
let main _ =
    run app
    0
