# Bundled ASKA (Windows) Assets

Place the ASKA Windows BepInEx 6 (Unity IL2CPP win-x64) archive in this folder as:

```text
aska-bepinex-windows.zip
```

## How it is used

1. `GameServer.API.csproj` automatically copies everything under `Assets/**` into both the build output and Docker publish output (`/app/Assets/GameTypes/aska-window/aska-bepinex-windows.zip`).
2. `GameServer.API` serves bundled assets at:
   - `GET /api/v2/gametypes/assets/aska-window` (list assets)
   - `GET /api/v2/gametypes/assets/aska-window/aska-bepinex-windows.zip` (download archive)
3. The `aska-window` GameType defaults `BEPINEX_DOWNLOAD_URL` to `/api/v2/gametypes/assets/aska-window/aska-bepinex-windows.zip`.
4. During Windows server deployment, `GameServer.API` streams this bundled zip directly to `GameServer.Windows.Agent` (`POST /api/mods/bepinex/install-archive`), which safely unwraps any nested `BepInExPack/` folder into the server root while preserving `BepInEx/plugins` and `BepInEx/config`.
