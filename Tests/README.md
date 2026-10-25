# Regression checks

Requires a .NET 9 or later SDK, the .NET 9 runtime, your Silverpine 1.7.3 game
installation with BepInEx 5, and a local decompiled `DialogBox.cs` export.
From the patcher project directory, run:

```powershell
./Tests/Run-Tests.ps1 -GameRoot "<Silverpine game root>" -NativeSource "<local DialogBox.cs export>"
```

Omit `-NativeSource` only when exactly one `Scripts/Assembly-CSharp/DialogBox.cs`
exists beneath the game's `export` folder. The script inserts the native
`DialogBox.AnimateText` method into `Fixture/NativeCoroutine.cs` using the tracked
test-double template. This generated file is git-ignored and must not be
published; the repository does not redistribute game-owned source.

The runner verifies that the generated method matches the local export, then
executes both the original and patched coroutine in isolated assembly contexts.
Cases cover NPC prefixes (including Lenora), rich text, emotes, sprite tags,
several languages, empty/long text, and native instant popups with literal stars
and acknowledgement waits. It checks completion callbacks, first-step rendering,
page selection, navigation readiness, and sound/wait behavior.

The runner also applies the patch to the real game assembly in memory, serializes
and rereads it, and verifies duplicate/incompatible patches fail before mutation.
It does not launch Silverpine, change saves, or write the patched game DLL.

Unity text layout and audio are test doubles. These tests prove text-processing
parity and coroutine/control flow, not actual font rendering, UI layout, or audio
playback in the Unity engine. No validation DLL should be installed into BepInEx.
