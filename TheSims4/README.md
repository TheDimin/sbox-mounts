# The Sims 4

This mount reads DBPF packages from the Steam installation of The Sims 4 (app ID 1222670). It registers models and object, floor, and wall catalog entries under `mount://sims4/`. It reads resource data when s&box requests it.

Open `TheSims4/.sbproj` in the s&box editor to work on the mount. Run the repository's `BuildMounts.bat` from the repository root to package it with the other mounts.

To package only this mount, run the following from the s&box engine source checkout. Replace the project path with the path to your mounts checkout.

```powershell
dotnet run --project engine/Tools/SboxBuild/SboxBuild.csproj -- build-mount --project E:/Projects/sbox-mounts/TheSims4/.sbproj
```

The Steam installation must be present to test asset loading. The mount uses the read-only filesystem supplied by s&box.
