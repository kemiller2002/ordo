/// One spelling for path-like references.
///
/// Evaluator references, boundary patterns and observed changes come from
/// different places: a person writes the first two, a host's version control
/// reports the third. They are compared here in one form, so `./tests/gate.sh`,
/// `tests\gate.sh` and `tests/x/../gate.sh` cannot pass for different files.
/// The text itself is never rewritten: a contract, a digest request and an
/// evaluator fingerprint keep the reference as it was written.
module Ordo.Core.ResourcePath

/// The path as segments. Both slashes separate; empty and `.` segments
/// disappear; `..` removes the segment before it. A `..` with nothing to
/// remove stays, because it points outside the root. It also stays after
/// `**`, because what that would remove is not known.
let segments (value: string) : string list =
    value.Replace('\\', '/').Split('/')
    |> Array.fold
        (fun kept segment ->
            match segment, kept with
            | ("" | "."), _ -> kept
            | "..", previous :: rest when previous <> ".." && previous <> "**" -> rest
            | _ -> segment :: kept)
        []
    |> List.rev

/// The path in its one compared spelling.
let normalize (value: string) : string = String.concat "/" (segments value)

/// Whether two references name the same resource.
let same (left: string) (right: string) = segments left = segments right

/// Whether a reference names something definite: at least one segment, and
/// no `..` left over after the first real segment. An evaluator reference
/// that does not would look protected and match nothing.
let isDefinite (value: string) =
    match segments value |> List.skipWhile ((=) "..") with
    | [] -> false
    | rest -> not (List.contains ".." rest)
