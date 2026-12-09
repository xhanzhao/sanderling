# Publishing Sanderling to the Rhino Package Manager

Sanderling is published with Yak, the command-line tool that ships with Rhino 8
(`C:\Program Files\Rhino 8\System\Yak.exe`). The package is owned by the
Rhino account that pushed it first, so always log in with the same account.

## Files

| File | Purpose |
| --- | --- |
| `manifest.yml` | Package name, version, authors, description, keywords, icon |
| `icon.png` | 256 x 256 transparent package icon shown in the Package Manager |
| `icon.svg` | Source of the icon (not packaged) |
| `build-yak.ps1` | Builds Release, stages `dist/`, runs `yak build` |

## Release checklist

1. Bump the version in **both** `Sanderling/Sanderling.csproj` (`<Version>`) and
   `yak/manifest.yml` (`version:`). Yak rejects a version that was already pushed.
   The script stops if the two differ.
2. Build and pack (from the repository root):

   ```powershell
   powershell -ExecutionPolicy Bypass -File yak\build-yak.ps1
   ```

   Use `-SkipBuild` if you just built Release in Visual Studio.
   The result is `yak\dist\Sanderling-<version>-rh8_<n>-win.yak`.
   `dist/` holds `manifest.yml`, `icon.png`, `net7.0\` and `net48\` (each with
   `Sanderling.rhp` and `Sanderling.rui`) and is rebuilt from scratch every time.
3. Log in if needed (opens a browser):

   ```powershell
   & "C:\Program Files\Rhino 8\System\Yak.exe" login
   ```

4. Push to the public server (use the file name the script printed):

   ```powershell
   & "C:\Program Files\Rhino 8\System\Yak.exe" push yak\dist\Sanderling-0.1.10-rh8_0-win.yak
   ```

5. Hide older versions so only the latest is listed:

   ```powershell
   & "C:\Program Files\Rhino 8\System\Yak.exe" yank Sanderling <old version>
   ```

## Notes

- The package name is `Sanderling`. Yak keeps the case of the first upload (which was
  lowercase), so McNeel changed the displayed name to `Sanderling` on the server in
  December 2026; the manifest now matches it. Keep `name: Sanderling`.
- After a release, the Package Manager can show stale data for up to 12 hours
  because the Yak server's responses are cached.
- A pushed version can't be overwritten or deleted, only yanked. Push a higher version instead.
- The `rh8_<n>` part of the file name comes from the RhinoCommon version the project
  references: the oldest Rhino 8 service release that is offered the package.
