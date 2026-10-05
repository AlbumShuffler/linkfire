module Expect

open Xunit

/// Structural equality with `=`. Used for Result and tuple values, which FsUnit's `should equal` rejects in this setup.
let equal (expected: 'a) (actual: 'a) : unit =
    Assert.True((actual = expected), $"expected %A{expected} but was %A{actual}")
