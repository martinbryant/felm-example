module CreateRequestTests

open Xunit
open Shared

let private validateJson (json: string) =
    let body = Server.parseNewTodo json
    Server.validate body

[<Fact>]
let ``a request without a priority defaults to medium`` () =
    let result = validateJson """{"description":"buy milk"}"""
    Assert.Equal(Ok("buy milk", Medium), result)

[<Fact>]
let ``a request can choose a priority`` () =
    let result = validateJson """{"description":" buy milk ","priority":"high"}"""
    Assert.Equal(Ok("buy milk", High), result)

[<Fact>]
let ``an unknown priority is rejected`` () =
    let result = validateJson """{"description":"buy milk","priority":"urgent"}"""
    Assert.Equal(Error "Priority must be low, medium or high", result)

[<Fact>]
let ``a blank description is rejected`` () =
    let result = validateJson """{"description":"  ","priority":"low"}"""
    Assert.Equal(Error "A description is required", result)
