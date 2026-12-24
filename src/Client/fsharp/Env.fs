module Env

open Fable.Core

type Env = { VITE_KEYCLOAK_URL: string }

type Meta = { env: Env }
type Import = { meta: Meta }

[<Global("import")>]
let importObj: Import = jsNative<Import>

let VITE_KEYCLOAK_URL = importObj.meta.env.VITE_KEYCLOAK_URL
