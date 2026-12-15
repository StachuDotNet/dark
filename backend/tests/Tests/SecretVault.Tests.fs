/// The per-machine secret vault: its file format, versions and reads.
module Tests.SecretVault

open Expecto
open Prelude

module SecretVault = LibExecution.HostSecrets
module HostSecurity = LibExecution.HostSecurity
module Permission = LibExecution.Permissions
module HttpClient = Builtins.Http.Client.Libs.HttpClient

let private bytes (s : string) = System.Text.Encoding.UTF8.GetBytes s

let private setAll (values : List<string>) : SecretVault.Vault * List<int64> =
  values
  |> List.fold
    (fun (vault, numbers) value ->
      let vault, n =
        SecretVault.set "Me.Mail.key" [ "api.mailgun.net" ] (bytes value) 0L vault
      vault, numbers @ [ n ])
    (SecretVault.empty, [])

let tests =
  testList
    "SecretVault"
    [ test "versions count up, and the two newest are kept" {
        let vault, numbers = setAll [ "a"; "b"; "c" ]
        Expect.equal numbers [ 1L; 2L; 3L ] "each set is the next version"
        let kept =
          Map.tryFind "Me.Mail.key" vault
          |> Option.defaultValue []
          |> List.map (fun (v : SecretVault.Version) -> v.number, v.value)
        Expect.equal
          kept
          [ (3L, bytes "c"); (2L, bytes "b") ]
          "newest first, two kept"
      }

      test "the file format round-trips" {
        let vault, _ = setAll [ "a"; "b" ]
        let vault, _ = SecretVault.set "Me.Sign.key" [] (bytes "s") 5L vault
        Expect.equal
          (SecretVault.fromBytes (SecretVault.toBytes vault))
          vault
          "read back as written"
      }

      test "a missing file is empty and a damaged one is an error" {
        let dir =
          System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            $"secret-vault-{System.Guid.NewGuid()}"
          )
        System.IO.Directory.CreateDirectory dir |> ignore<System.IO.DirectoryInfo>
        try
          let paths = HostSecurity.ProtectedPaths.forInstance dir None
          Expect.equal
            (SecretVault.read paths)
            (Ok SecretVault.empty)
            "missing is empty"
          System.IO.File.WriteAllBytes(
            System.IO.Path.Combine(dir, SecretVault.fileName),
            bytes "not a vault"
          )
          Expect.isError (SecretVault.read paths) "damaged is an error, never empty"
        finally
          System.IO.Directory.Delete(dir, true)
      }

      test "hosts are exact names or *.domain, which leaves out the domain itself" {
        let hosts = [ "api.mailgun.net"; "*.eu.mailgun.net" ]
        let allowed = SecretVault.hostAllowed hosts
        Expect.isTrue (allowed "api.mailgun.net") "an exact name"
        Expect.isTrue (allowed "API.Mailgun.net.") "in any case, with a final dot"
        Expect.isTrue (allowed "a.b.eu.mailgun.net") "anything under a wildcard"
        Expect.isFalse (allowed "eu.mailgun.net") "but not the wildcard's own domain"
        Expect.isFalse (allowed "mailgun.net") "not a parent of an exact name"
        Expect.isFalse (allowed "api.mailgun.net.evil.com") "not a longer name"
        Expect.isFalse
          (SecretVault.hostAllowed [ "*" ] "a.com")
          "a bare * matches nothing"
      }

      test "a secret grant covers its own name only" {
        let request =
          match Permission.Request.secret "Me.Mail.key" with
          | Ok r -> r
          | Error e -> failtest e
        let policy names =
          Permission.Policy.create [ Permission.Rule.Secret names ] []
        Expect.isTrue
          (Permission.Policy.allows
            request
            (policy (Permission.Scope.Only "Me.Mail.key")))
          "the named secret"
        Expect.isFalse
          (Permission.Policy.allows
            request
            (policy (Permission.Scope.Only "Me.Mail.other")))
          "not another"
        Expect.isTrue
          (Permission.Policy.allows request (policy Permission.Scope.All))
          "`secret *` covers every secret"
        Expect.equal
          (Permission.Request.suggestRule request)
          (Permission.Suggestion.Paste "secret 'Me.Mail.key'")
          "a denial offers the exact grant"
      }

      test "a secret header goes only to hosts it may" {
        let secret : HttpClient.SecretHeader =
          { header = "Authorization"
            value = "Bearer v"
            allows = SecretVault.hostAllowed [ "api.mailgun.net" ] }
        let hop uri headers : HttpClient.Hop =
          { method = "GET"; uri = uri; headers = headers; body = [||] }
        Expect.equal
          (HttpClient.secretHeadersFor
            [ secret ]
            (hop "https://api.mailgun.net/v3" []))
          [ "Authorization", "Bearer v" ]
          "added for a listed host"
        Expect.equal
          (HttpClient.secretHeadersFor [ secret ] (hop "https://elsewhere.com/" []))
          []
          "left off for any other, as after a redirect"
        Expect.equal
          (HttpClient.secretHeadersFor
            [ secret ]
            (hop "https://api.mailgun.net/" [ "authorization", "mine" ]))
          [ "authorization", "mine" ]
          "a header the request already has is kept"
      } ]
