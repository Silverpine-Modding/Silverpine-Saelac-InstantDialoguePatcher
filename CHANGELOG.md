# Changelog

## 1.2.0

- Buffer both native formatting and display loops, reuse the character capture
  within a reply, and omit the two extra language scans used only for typing speed.
  Only the clear, optional name prefix and completed reply reach the text label.
- Prevent immediate completion from overwriting a nested turn's input handler
  or popup coroutine. Treat a null text argument as empty so controls can recover.
- Refresh page counts for initialized but temporarily inactive labels. Keep
  normal first-page selection and manual navigation.
- Prepare edits on detached method bodies. On an incompatible or duplicate
  patch, log the reason and leave the existing assembly edits in place instead
  of throwing and causing BepInEx 5 to discard other preloader changes.
- Expand regression checks for Unicode, malformed emotes, navigation, nested
  callbacks, allocation scaling and interoperability with other preloaders.

## 1.1.0 - 2026-10-25

- Run Silverpine's original NPC character-processing loop to completion in one
  frame, skipping only its presentation delays, typing sounds, and automatic
  page advancement.
- Preserve native speaker prefixes, emote-marker handling, italics, colors,
  fonts, sprite markup, and language-specific spacing instead of using a
  separate formatter or removing every asterisk globally.
- Select page 1 and refresh TextMeshPro layout before navigation controls and
  completion callbacks update, retaining manual navigation for long replies.
- Leave ordinary instant popups/signs, literal asterisks, notification sounds,
  and acknowledgement delays unchanged.
- Validate coroutine anchors before modification, reject duplicate or
  incompatible patching, and expand short branches to prevent range overflow.
- Add regression checks against a locally generated native-coroutine fixture
  and the installed game assembly. Game source and dependencies are not shipped.

Built for Silverpine 1.7.3 and BepInEx 5. Mods that use dialogue-animation
completion to stop voice/music may still need their own instant-text support.
Unity layout/audio are represented by test doubles; tests are not a live-game
visual or audio compatibility guarantee.
