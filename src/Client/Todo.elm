module Todo exposing (Event(..), HistoryItem, Priority(..), Todo, decoder, encodeNew, eventName, historyDecoder, isCompleted, isDeleted, priorities, priorityFromValue, priorityLabel, priorityValue)

{-| The todo domain types and their JSON, as served by `/api/todo`.
-}

import Iso8601
import Json.Decode as Decode exposing (Decoder)
import Json.Encode as Encode
import Time


type alias Todo =
    { id : String
    , description : String
    , priority : Priority
    , created : Time.Posix
    , completed : Maybe Time.Posix
    , deleted : Maybe Time.Posix
    }


{-| Chosen when a todo is created; it can't be changed afterwards.
-}
type Priority
    = Low
    | Medium
    | High


type Event
    = Created String
    | Completed
    | Deleted


type alias HistoryItem =
    { at : Time.Posix
    , event : Event
    }


priorities : List Priority
priorities =
    [ Low, Medium, High ]


{-| How a priority reads in the UI.
-}
priorityLabel : Priority -> String
priorityLabel priority =
    case priority of
        Low ->
            "Low"

        Medium ->
            "Medium"

        High ->
            "High"


{-| How a priority travels in the API: `"low"`, `"medium"` or `"high"`.
-}
priorityValue : Priority -> String
priorityValue priority =
    case priority of
        Low ->
            "low"

        Medium ->
            "medium"

        High ->
            "high"


priorityFromValue : String -> Maybe Priority
priorityFromValue value =
    case value of
        "low" ->
            Just Low

        "medium" ->
            Just Medium

        "high" ->
            Just High

        _ ->
            Nothing


priorityDecoder : Decoder Priority
priorityDecoder =
    let
        fromValue value =
            case priorityFromValue value of
                Just priority ->
                    Decode.succeed priority

                Nothing ->
                    Decode.fail ("Unknown priority: " ++ value)
    in
    Decode.string |> Decode.andThen fromValue


isCompleted : Todo -> Bool
isCompleted todo =
    todo.completed /= Nothing


isDeleted : Todo -> Bool
isDeleted todo =
    todo.deleted /= Nothing


eventName : Event -> String
eventName event =
    case event of
        Created _ ->
            "Created"

        Completed ->
            "Completed"

        Deleted ->
            "Deleted"


decoder : Decoder Todo
decoder =
    let
        optionalTime =
            Decode.nullable Iso8601.decoder

        id =
            Decode.field "id" Decode.string

        description =
            Decode.field "description" Decode.string

        priority =
            Decode.field "priority" priorityDecoder

        created =
            Decode.field "created" Iso8601.decoder

        completed =
            Decode.field "completed" optionalTime

        deleted =
            Decode.field "deleted" optionalTime
    in
    Decode.map6 Todo id description priority created completed deleted


encodeNew : String -> Priority -> Encode.Value
encodeNew description priority =
    let
        descriptionValue =
            Encode.string description

        priorityText =
            priorityValue priority

        priorityJson =
            Encode.string priorityText
    in
    Encode.object [ ( "description", descriptionValue ), ( "priority", priorityJson ) ]


historyDecoder : Decoder (List HistoryItem)
historyDecoder =
    let
        at =
            Decode.field "at" Iso8601.decoder

        event =
            Decode.field "event" Decode.string
                |> Decode.andThen eventDecoder
    in
    Decode.list (Decode.map2 HistoryItem at event)


eventDecoder : String -> Decoder Event
eventDecoder kind =
    case kind of
        "created" ->
            Decode.field "description" Decode.string |> Decode.map Created

        "completed" ->
            Decode.succeed Completed

        "deleted" ->
            Decode.succeed Deleted

        _ ->
            Decode.fail ("Unknown todo event: " ++ kind)
