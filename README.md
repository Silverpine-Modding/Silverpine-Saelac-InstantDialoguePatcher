# Instant Dialogue preloader patcher

Rewrites Silverpine's compiled `DialogBox.AnimateText` coroutine before
`Assembly-CSharp` loads. The game's rich-text and speaker-name preprocessing
still runs, but the per-character rendering loop is replaced with full text
assignment and the completed text starts on TextMeshPro page 1.

Version 1.0.2 also concatenates Silverpine's separately prepared NPC-name
prefix with the complete sentence when using the instant branch.

Version 1.0.3 removes the residual `*` emote markers after the original
formatting pass, matching the animated renderer's visible output.

Version 1.0.4 forces TextMeshPro to rebuild its page layout before Silverpine
updates the page-arrow states, restoring scrolling for long responses.

Install `InstantDialoguePatcher.dll` into `BepInEx/patchers`.

## Credits

Created by **Saelac and ChatGPT**.
