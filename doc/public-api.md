# Public API

What SharpWebRTC and SharpWHIP expose is written down, and a removal from it does not build until it is
written down too, an addition warns until it is. Two checks do this, both on every `dotnet build` of
either library:

- **The API files.** `PublicAPI.Shipped.txt` and `PublicAPI.Unshipped.txt` next to the project list
  its public types and members. They are the same on all four target frameworks. Shipped is the API
  as released; Unshipped is what changed since. A public symbol missing from them is a warning,
  RS0016, until it is listed - an addition breaks no one - and a listed one that is gone fails the
  build with RS0017.
- **Package validation.** The package being built is checked for its target frameworks agreeing
  with one another: what netstandard2.0 offers, net472, net10.0 and net11.0 have to offer too. Once
  the library has a release, it is compared with that release as well, and every binary or source
  breaking change fails the build with a CP error: a member added to an interface or an abstract
  class among them, which breaks whoever implements it.

## Adding to the API

List what the RS0016 warnings name: accept their fix in the IDE ("Add to public API"), or from the
command line:

```
dotnet format analyzers src/SharpWebRTC/SharpWebRTC.csproj --diagnostics RS0016 --severity warn
dotnet format analyzers src/SharpWHIP/SharpWHIP.csproj --diagnostics RS0016 --severity warn
```

The new lines land in `PublicAPI.Unshipped.txt`.

A member that only some frameworks have, inside an `#if`, is better kept internal, so that the API
stays the same on all four.

## Removing or changing the API

RS0017 names what disappeared. Moving its line from Shipped to Unshipped with a `*REMOVED*` prefix
records the removal; a member whose signature changed is a removal of the old line and an addition
of the new one.

If package validation then reports a CP error, the change breaks code built against another
framework or, once there is one, the last release. When that is intended, record it:

```
dotnet build src/SharpWebRTC/SharpWebRTC.csproj -c Release -p:ApiCompatGenerateSuppressionFile=true
```

That writes `CompatibilitySuppressions.xml` next to the project. Say in the pull request what broke.

Validation runs as part of the build, because the build packs. `dotnet pack` on its own does not
rebuild and validates whatever binaries are already in `bin`.

## Releasing

1. Move every line of `PublicAPI.Unshipped.txt` into `PublicAPI.Shipped.txt`, dropping the
   `*REMOVED*` lines together with the shipped lines they remove.
2. Once the release is on nuget.org, set `PackageValidationBaselineVersion` in the project to it
   (the first release adds the property), and delete or regenerate any
   `CompatibilitySuppressions.xml`.
