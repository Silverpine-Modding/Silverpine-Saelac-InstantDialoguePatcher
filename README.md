# Instant Dialogue preloader patcher

Version 1.2.0 displays a completed NPC response in one frame, without typing
pauses, per-character sounds or automatic page changes. It does not change
how long the AI takes to generate the response.

The native code handles speaker names, emote markers, italics, colors, font
tags, and sprite markup. There is no separate text formatter or global
asterisk replacement. Ordinary instant popups and signs retain their original
literal content and acknowledgement delays. Both native character passes use
per-reply buffers, so the UI no longer receives an update for every letter.

After an NPC response is complete, the patch selects page 1 and forces a
TextMeshPro layout update before Silverpine updates the navigation arrows.
Manual page navigation remains available for long replies. The input handler
is set before synchronous completion so a callback can safely start a new turn.

Install `InstantDialoguePatcher.dll` into `BepInEx/patchers`.

Built for Silverpine 1.7.3. Install only one copy of this preloader; leave the
obsolete `InstantDialogue` runtime plugin disabled. Restart the game after
updating. This changes the loaded assembly in memory, not the game's DLL on disk.

The patcher checks both `DialogBox.AnimateText` and its caller `DisplayText`.
If the expected code is missing, already patched, or incompatible, it logs
`[InstantDialoguePatcher] Skipped` and leaves both methods alone. Check the
BepInEx log for that message if the typewriter effect returns.

The NPC animation now completes immediately. Mods that use animation completion
as the lifetime of dialogue voice/music still need their own instant-text
compatibility; this patch does not extend audio playback or change Modding Tools.

## Build and test

Build with a .NET SDK and the Mono.Cecil dependency from your BepInEx 5 install:

```powershell
dotnet build -c Release -p:GameRoot="<Silverpine game root>"
```

The release DLL is written to `bin/Release/netstandard2.0/`.
Run the formatting and coroutine regression checks with .NET 9 or later SDK
and the .NET 9 runtime:

```powershell
./Tests/Run-Tests.ps1 -GameRoot "<Silverpine game root>" -NativeSource "<local DialogBox.cs export>"
```

Tests use your own local Silverpine 1.7.3 source export; no game source or
game/runtime dependencies are included in the repository or release package.
See [test details](Tests/README.md) and the [changelog](CHANGELOG.md).

## Credits

Created by **Saelac and ChatGPT**.
