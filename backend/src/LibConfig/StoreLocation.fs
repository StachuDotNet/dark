/// Where this instance's store lives.
module LibConfig.StoreLocation

/// `~/.darklang`, for every build. The CLR's `UserProfile` ignores the environment on Windows, so
/// `USERPROFILE` is read first there.
let defaultDirectory () : string =
  let fromEnv name =
    match System.Environment.GetEnvironmentVariable name with
    | null
    | "" -> None
    | value -> Some value
  let home =
    (if System.OperatingSystem.IsWindows() then fromEnv "USERPROFILE" else None)
    |> Option.defaultWith (fun () ->
      System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile))
  System.IO.Path.Combine(home, ".darklang")

/// `dark [flags] --store <dir> <command> ...`: the <dir> named among the flags before the command.
let rec fromArgs (args : List<string>) : Option<string> =
  match args with
  | "--store" :: dir :: _ -> Some dir
  | ("--branch" | "--cli-under-test" | "--test-worker") :: _ :: rest -> fromArgs rest
  | flag :: rest when flag.StartsWith "-" -> fromArgs rest
  | _ -> None

/// The `--store` directory this process was started with, else <fn defaultDirectory>.
let directory () : string =
  match
    System.Environment.GetCommandLineArgs() |> Array.toList |> List.tail |> fromArgs
  with
  | Some dir -> System.IO.Path.GetFullPath dir
  | None -> defaultDirectory ()
