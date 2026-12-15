# Regression checks

Requires a .NET 9 or later SDK, the .NET 9 runtime, your Silverpine 1.7.3 game
installation with BepInEx 5, and a local decompiled `DialogBox.cs` export.
From the patcher project directory, run:

```powershell
./Tests/Run-Tests.ps1 -GameRoot "<Silverpine game root>" -NativeSource "<local DialogBox.cs export>"
```

Omit `-NativeSource` only when exactly one `export/*/Scripts/Assembly-CSharp/DialogBox.cs`
exists under the game root. Only use a trusted local export: its C# is compiled
and executed. The script inserts the native `DialogBox.DisplayText` and
`DialogBox.AnimateText` methods into `Fixture/NativeCoroutine.cs` using the tracked
test-double template. This generated file is git-ignored and must not be
published; the repository does not redistribute game-owned source.

The runner verifies that the generated methods match the local export, then
executes original and patched code in isolated assembly contexts. The fixture
targets .NET Standard 2.0 to match Unity's character-concatenation instructions.
Cases cover NPC prefixes (including Lenora), rich text, emotes, sprite tags,
several languages, empty/long text, and native instant popups with literal stars
and acknowledgement waits. It checks completion callbacks, first-step rendering,
page selection, navigation after inactive/empty/short replies, mixed Unicode
markup, null arguments, reentrant turns, and sound/wait behavior.

The allocation check measures a warmed, synchronous reply without JSON or
reflection overhead using `GC.GetAllocatedBytesForCurrentThread`. Four times
the input should use less than six times the allocations, with a 1 MiB ceiling
for a 4,096-character emote-heavy case. Exact values vary by runtime.

The runner also applies the patch to the real game assembly in memory, serializes
and rereads it, and verifies duplicate/incompatible patches skip both methods
without throwing. The intentional `Skipped` messages in these cases are expected.
It does not launch Silverpine, change saves, or write the patched game DLL.

Unity text layout and audio are test doubles. These tests prove text-processing
parity and coroutine/control flow, not actual font rendering, UI layout, or audio
playback in the Unity engine. No validation DLL should be installed into BepInEx.
