module EventSourcing.EventTypes

open System
open System.Text.Json
open System.Text.Json.Serialization
open Marten
open Microsoft.FSharp.Reflection

/// The runtime type Marten sees for a union case: the compiler-generated nested class.
/// Fieldless cases are singletons of a `_Case` class, so it comes from an instance.
let caseType (unionType: Type) (case: UnionCaseInfo) : Type =
    let fields = case.GetFields()

    if fields.Length = 0 then
        let instance = FSharpValue.MakeUnion(case, [||])
        instance.GetType()
    else
        unionType.GetNestedType case.Name

let private camelCase (name: string) =
    JsonNamingPolicy.CamelCase.ConvertName name

/// How the values inside an event are written: camelCase names, and fieldless unions
/// (like a priority) as their camelCase name, e.g. "high".
let private valueOptions () =
    let options =
        JsonSerializerOptions(PropertyNamingPolicy = JsonNamingPolicy.CamelCase)

    let fsharp =
        JsonFSharpOptions.Default().WithUnionUnwrapFieldlessTags().WithUnionTagNamingPolicy(JsonNamingPolicy.CamelCase)

    options.Converters.Add(JsonFSharpConverter fsharp)
    options

let private isOption (propertyType: Type) =
    propertyType.IsGenericType
    && propertyType.GetGenericTypeDefinition() = typedefof<option<_>>

/// Stores each case of an event union as just its data; the pinned event type alias
/// (see `eventUnion`) says which case it is, so the name is never written to the JSON:
///  - a fieldless case is `{}`,
///  - a case with a single record field is that record, e.g. `{"id":…,"description":…}`,
///  - any other case is an object of its camelCased fields, e.g. `{"body":"…"}`.
/// Reading is by the concrete case type Marten asks for, which its alias identifies.
type EventUnionConverter<'union>() =
    inherit JsonConverter<'union>()

    let unionType = typeof<'union>
    let cases = FSharpType.GetUnionCases unionType
    let values = valueOptions ()

    let isRecordCase (case: UnionCaseInfo) =
        let fields = case.GetFields()
        fields.Length = 1 && FSharpType.IsRecord fields[0].PropertyType

    override _.CanConvert(typeToConvert: Type) =
        typeToConvert = unionType || typeToConvert.IsSubclassOf unionType

    override _.Write(writer: Utf8JsonWriter, value: 'union, _: JsonSerializerOptions) =
        let case, fieldValues = FSharpValue.GetUnionFields(box value, unionType)
        let fieldInfos = case.GetFields()

        if isRecordCase case then
            let record = fieldValues[0]
            JsonSerializer.Serialize(writer, record, record.GetType(), values)
        else
            writer.WriteStartObject()

            for index in 0 .. fieldValues.Length - 1 do
                let name = camelCase fieldInfos[index].Name
                writer.WritePropertyName name
                let fieldValue = fieldValues[index]
                JsonSerializer.Serialize(writer, fieldValue, fieldInfos[index].PropertyType, values)

            writer.WriteEndObject()

    override _.Read(reader: byref<Utf8JsonReader>, typeToConvert: Type, _: JsonSerializerOptions) : 'union =
        let found =
            cases |> Array.tryFind (fun case -> caseType unionType case = typeToConvert)

        match found with
        | None -> raise (NotSupportedException $"{typeToConvert} is not a case of {unionType}")
        | Some case ->
            let fieldInfos = case.GetFields()

            if fieldInfos.Length = 0 then
                reader.Skip()
                FSharpValue.MakeUnion(case, [||]) :?> 'union
            elif isRecordCase case then
                let record = JsonSerializer.Deserialize(&reader, fieldInfos[0].PropertyType, values)
                FSharpValue.MakeUnion(case, [| record |]) :?> 'union
            else
                use document = JsonDocument.ParseValue(&reader)
                let root = document.RootElement

                let readField (info: Reflection.PropertyInfo) : obj =
                    let name = camelCase info.Name
                    let present, element = root.TryGetProperty name

                    if present then
                        JsonSerializer.Deserialize(element, info.PropertyType, values)
                    elif isOption info.PropertyType then
                        null
                    else
                        raise (JsonException $"{typeToConvert} is missing its '{name}' field")

                let args = fieldInfos |> Array.map readField
                FSharpValue.MakeUnion(case, args) :?> 'union

/// `TodoCreatedV2` -> `todo_created_v2`: the alias an event gets unless it is overridden.
let snakeCase (name: string) : string =
    let startsWord (index: int) =
        let current = name[index]
        let previous = name[index - 1]
        let hasNext = index + 1 < name.Length

        Char.IsUpper current
        && (Char.IsLower previous
            || Char.IsDigit previous
            || (Char.IsUpper previous && hasNext && Char.IsLower name[index + 1]))

    let piece (index: int) =
        let letter = string (Char.ToLowerInvariant name[index])

        if index > 0 && startsWord index then
            "_" + letter
        else
            letter

    let pieces = Seq.init name.Length piece
    String.Concat pieces

/// An event union with its stored event type names, ready to hand to
/// `StoreSetup.addEventSourcing`. `Aliases` pairs each case name with its alias.
type EventUnion =
    {
        Converter: JsonConverter
        Register: StoreOptions -> unit
        Aliases: (string * string) list
    }

/// Gives every case of an event union a stored event type name: the snake_case of its
/// case name (`TodoCompleted` -> `todo_completed`), so a new event needs nothing else.
///
/// Because the name is derived, renaming a case changes what is stored. Guard against that
/// with a test that pins the aliases already in use (`Aliases`). Fails at startup if two
/// cases end up with the same alias.
let eventUnion<'union> () : EventUnion =
    let unionType = typeof<'union>
    let cases = FSharpType.GetUnionCases unionType
    let aliasFor (case: UnionCaseInfo) = snakeCase case.Name

    let aliases =
        cases |> Array.map (fun case -> case.Name, aliasFor case) |> List.ofArray

    let repeated =
        aliases
        |> List.map snd
        |> List.countBy id
        |> List.filter (fun (_, count) -> count > 1)
        |> List.map fst

    if not repeated.IsEmpty then
        let names = String.Join(", ", repeated)
        invalidOp $"Event aliases for {unionType.Name} are wrong: alias used twice: {names}"

    let register (options: StoreOptions) =
        for case in cases do
            let alias = aliasFor case
            let eventType = caseType unionType case
            options.Events.MapEventType(eventType, alias)

    {
        Converter = EventUnionConverter<'union>()
        Register = register
        Aliases = aliases
    }
