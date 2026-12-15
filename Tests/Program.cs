using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using InstantDialoguePatcher;
using Mono.Cecil;
using Mono.Cecil.Cil;

if (args.Length != 2) throw new ArgumentException("Expected <game-root> <local-DialogBox.cs>; use Tests/Run-Tests.ps1.");
string root = Path.GetFullPath(args[0]);
string project = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
string fixturePath = Path.Combine(project, "Tests", "Fixture", "bin", "Release", "netstandard2.0", "NativeDialogueFixture.dll");
int checks = 0;
void Check(bool valid, string message)
{
    if (!valid) throw new Exception("FAIL: " + message);
    checks++;
}

string ExtractMethod(string source, string endMarker)
{
    int start = source.IndexOf("public void DisplayText(string text,", StringComparison.Ordinal);
    if (start < 0) throw new Exception("Could not find native DisplayText source.");
    int end = source.IndexOf(endMarker, start, StringComparison.Ordinal);
    if (end < 0) throw new Exception("Could not extract native coroutine source.");
    return source[start..end].Replace("\r\n", "\n").Trim();
}
string exported = File.ReadAllText(Path.GetFullPath(args[1]));
string fixtureSource = File.ReadAllText(Path.Combine(project, "Tests", "Fixture", "NativeCoroutine.cs"));
Check(ExtractMethod(exported, "public async void SendInput()") == ExtractMethod(fixtureSource, "public static object Run("),
    "fixture contains the exact original DisplayText and AnimateText methods");

using var fixture = AssemblyDefinition.ReadAssembly(fixturePath);
Patcher.Patch(fixture);
using var fixtureBytes = new MemoryStream();
fixture.Write(fixtureBytes);
fixtureBytes.Position = 0;
var originalContext = new AssemblyLoadContext("NativeOriginal", isCollectible: true);
var patchedContext = new AssemblyLoadContext("NativePatched", isCollectible: true);
Assembly originalAssembly = originalContext.LoadFromAssemblyPath(fixturePath);
Assembly patchedAssembly = patchedContext.LoadFromStream(fixtureBytes);
MethodInfo originalRun = originalAssembly.GetType("DialogBox")!.GetMethod("Run")!;
MethodInfo patchedRun = patchedAssembly.GetType("DialogBox")!.GetMethod("Run")!;
JsonElement Run(MethodInfo method, string? input, bool instant, string name, bool show) =>
    JsonSerializer.SerializeToElement(method.Invoke(null, new object?[] { input, instant, name, show }));
string Prefix(string name) => "<font=\"CinzelDecorative-Regular SDF\">" + name + ":</font> ";
string[] lines =
{
    Prefix("Lenora") + "Hello there.",
    Prefix("Lenora") + "*She smiles.* Hello! *She waves.*",
    Prefix("Lenora") + "*one* *two*\nWait... What?",
    Prefix("Lenora") + "<color=yellow>5</color><sprite=\"sprite_ui_coin\" name=\"coin\"> is the price.",
    Prefix("Lenora") + "<b>Bold</b> and <i>italic</i>. <color=#abcdef>Color</color>",
    Prefix("Lenora") + "Привет! *Она улыбается.*",
    Prefix("Lenora") + "你好。*她笑了。*",
    Prefix("Lenora") + "こんにちは！*微笑む。*",
    Prefix("Lenora") + "*unfinished action",
    Prefix("Lenora") + "***",
    "Lenora: No special font prefix here.",
    Prefix("Someone Else") + "Different active speaker.",
    Prefix("Lenora"),
    Prefix("Lenora") + "🧭 *café* 𝄞 e\u0301\r\n<<tag>>**",
    Prefix("Lenora") + "<b>*one*</b>*another*<color=blue>***</color>",
    "No prefix *and no closing tag <color=#aa2233",
    new string('x', 100),
    new string('x', 101),
    "",
    Prefix("Lenora") + string.Concat(Enumerable.Repeat("*Action.* A longer response with punctuation!\n", 100))
};
foreach (string input in lines)
{
    JsonElement before = Run(originalRun, input, false, "Lenora", true);
    JsonElement after = Run(patchedRun, input, false, "Lenora", true);
    foreach (string field in new[] { "Text", "LineSpacing", "Callbacks", "CallbackText", "Animating", "Spinner", "ShowCalls", "Interactable" })
        Check(before.GetProperty(field).ToString() == after.GetProperty(field).ToString(), "NPC result matches native " + field);
    Check(!after.GetProperty("FirstMove").GetBoolean() && after.GetProperty("Waits").GetArrayLength() == 0,
        "NPC rendering completes on the first MoveNext without any yield");
    Check(after.GetProperty("FirstText").GetString() == after.GetProperty("Text").GetString(), "full text available immediately");
    Check(after.GetProperty("Page").GetInt32() == 1 && after.GetProperty("CallbackPage").GetInt32() == 1, "first page before callback");
    Check(after.GetProperty("PageWrites").EnumerateArray().All(page => page.GetInt32() == 1), "no automatic page advancement");
    Check(after.GetProperty("LayoutCalls").GetInt32() == 1, "exactly one final layout update");
    Check(after.GetProperty("TextWrites").GetInt32() <= 3, "at most clear, speaker prefix and completed reply");
    Check(after.GetProperty("Plays").GetInt32() == 0 && after.GetProperty("OneShots").GetInt32() == 0, "no burst of character sounds or extra notification");
    Check(after.GetProperty("Callbacks").GetInt32() == 1 && !after.GetProperty("Animating").GetBoolean(), "completion state and callback");
    int pages = (before.GetProperty("Text").GetString()!.Length + 99) / 100;
    Check(after.GetProperty("DownEnabled").GetBoolean() == (pages > 1) &&
        after.GetProperty("CallbackPages").GetInt32() == pages, "page count ready before controls/callback");
}
Console.WriteLine($"PASS: native NPC output matched for {lines.Length} cases (Lenora, rich text, emotes, gold sprite, languages, long text).");

var api = patchedRun.DeclaringType!;
Check((bool)api.GetMethod("Navigation")!.Invoke(null, null)!,
    "inactive label, manual navigation and long-to-short or empty transitions");
Check((string)api.GetMethod("NestedTurn")!.Invoke(null, null)! == "first;second;popup;1;last",
    "completion sees its own input callback and cannot overwrite a nested turn or popup handle");
foreach (bool instant in new[] { false, true })
{
    var missing = Run(patchedRun, null, instant, "", false);
    Check(missing.GetRawText() == Run(patchedRun, "", instant, "", false).GetRawText(),
        "null response completes as empty text without stranding controls");
}
var measure = api.GetMethod("Measure")!.CreateDelegate<Action<string>>();
long Allocations(int length)
{
    string input = string.Concat(Enumerable.Repeat("Hello! *smiles* ", length / 16));
    measure(input);
    long start = GC.GetAllocatedBytesForCurrentThread();
    measure(input);
    return GC.GetAllocatedBytesForCurrentThread() - start;
}
long small = Allocations(1024), large = Allocations(4096);
Check(large < small * 6 && large < 1024 * 1024, "bounded, near-linear allocations on emote-heavy replies");
Console.WriteLine($"PASS: nested turns, null replies and allocations (1024/4096 characters: {small:N0}/{large:N0} bytes).");

var random = new Random(173);
string[] fragments = { " *", "*", " ", ".", "!!", "\n", "<", ">", "<i>", "</i>", "<color=#fd2>",
    "x", "é", "あ", "Я", "🧭", "\t", "™", "\r\n", "<sprite=1>" };
for (int n = 0; n < 128; n++)
{
    string name = n % 3 == 0 ? "" : "Lenora";
    string line = (n % 2 == 0 ? Prefix("Lenora") : "") +
        string.Concat(Enumerable.Range(0, n).Select(_ => fragments[random.Next(fragments.Length)]));
    bool show = n % 5 != 0;
    var native = Run(originalRun, line, false, name, show);
    var instant = Run(patchedRun, line, false, name, show);
    Check(native.GetProperty("Text").GetString() == instant.GetProperty("Text").GetString() &&
        native.GetProperty("LineSpacing").GetDouble() == instant.GetProperty("LineSpacing").GetDouble() &&
        instant.GetProperty("ShowCalls").GetInt32() == (show ? 1 : 0) &&
        !instant.GetProperty("FirstMove").GetBoolean(), $"mixed markup case {n}");
}
Console.WriteLine("PASS: 128 deterministic mixed-markup and Unicode cases.");

foreach (string name in new[] { "", "Lenora" })
foreach (string input in new[] { "2 * 3 = 6", "literal ** stars *", "A popup with <b>rich text</b>.", "Type \"OK\" to acknowledge this message.", "" })
{
    JsonElement before = Run(originalRun, input, true, name, false);
    JsonElement after = Run(patchedRun, input, true, name, false);
    Check(before.GetRawText() == after.GetRawText(), "ordinary instant dialogs unchanged, including literal stars, sound and waits");
}
Console.WriteLine("PASS: 10 ordinary popup/sign cases unchanged, including acknowledgement waits.");

// Validate the actual installed game binary too, without modifying it on disk.
using var game = AssemblyDefinition.ReadAssembly(Path.Combine(root, "Silverpine_Data", "Managed", "Assembly-CSharp.dll"));
Patcher.Patch(game);
using var gameBytes = new MemoryStream();
game.Write(gameBytes);
gameBytes.Position = 0;
using var reread = AssemblyDefinition.ReadAssembly(gameBytes);
MethodDefinition MoveNext(AssemblyDefinition assembly) => assembly.MainModule.Types.Single(type => type.Name == "DialogBox")
    .NestedTypes.Single(type => type.Name.Contains("<AnimateText>"))
    .Methods.Single(method => method.Name == "MoveNext");
MethodDefinition gameMethod = MoveNext(reread);
Check(gameMethod.Body.Instructions.Count(instruction => instruction.OpCode == OpCodes.Ldfld &&
    instruction.Operand is FieldReference field && field.Name == "instant") == 3, "all original instant checks remain");
Check(!gameMethod.Body.Instructions.Any(instruction => instruction.OpCode.OperandType == OperandType.ShortInlineBrTarget),
    "short branch ranges cannot overflow");
Check(gameMethod.Body.Instructions.Count(instruction => instruction.Operand is MethodReference method && method.Name == "ForceMeshUpdate") == 1,
    "one mesh update in actual game");
MethodDefinition Display(AssemblyDefinition a) => a.MainModule.GetType("DialogBox").Methods.Single(m => m.Name == "DisplayText");
Check(gameMethod.Body.Instructions.Count(i => i.Operand is MethodReference m &&
    m.DeclaringType.FullName == "System.Text.StringBuilder" && m.Name == "Append") == 5,
    "both game loops use buffered appends");
Check(!reread.MainModule.AssemblyReferences.Any(a => a.Name is "InstantDialoguePatcher" or "System.Private.CoreLib"),
    "no patcher or host runtime dependencies injected into game");
Check(Display(reread).Body.Instructions.Single(i => i.OpCode == OpCodes.Stfld &&
    i.Operand is FieldReference f && f.Name == "inputCallback").Offset <
    Display(reread).Body.Instructions.Single(i => i.Operand is MethodReference m && m.Name == "StartCoroutine").Offset,
    "game assigns handler before synchronous completion");

void CheckSkipped(AssemblyDefinition assembly, string reason)
{
    var move = MoveNext(assembly);
    var display = Display(assembly);
    var originalMove = move.Body;
    var originalDisplay = display.Body;
    string Describe(MethodDefinition m) => string.Join("\n", m.Body.Instructions) + string.Join(",",
        m.Body.Variables.Select(v => v.VariableType.FullName));
    string snapshot = Describe(move) + Describe(display);
    Patcher.Patch(assembly);
    Check(move.Body == originalMove && display.Body == originalDisplay &&
        snapshot == Describe(move) + Describe(display), reason + ": neither original body changed");
}
CheckSkipped(reread, "duplicate patch");
void Incompatible(string reason, Action<MethodDefinition,MethodDefinition> change)
{
    using var altered = AssemblyDefinition.ReadAssembly(Path.Combine(root, "Silverpine_Data", "Managed", "Assembly-CSharp.dll"));
    change(MoveNext(altered), Display(altered));
    CheckSkipped(altered, reason);
}
Incompatible("missing character delay", (move, _) =>
{
    var delay = move.Body.Instructions.First(i => i.OpCode == OpCodes.Newobj &&
        i.Operand is MethodReference m && m.DeclaringType.FullName == "UnityEngine.WaitForSecondsRealtime");
    delay.OpCode = OpCodes.Nop;
    delay.Operand = null;
});
Incompatible("late caller mismatch", (_, display) =>
{
    var handler = display.Body.Instructions.Single(i => i.Operand is FieldReference f && f.Name == "inputCallback");
    handler.Previous.OpCode = OpCodes.Ldnull;
});
Incompatible("altered formatter", (move, _) =>
{
    var concat = move.Body.Instructions.First(i => i.Operand is MethodReference m && m.Name == "Concat");
    concat.OpCode = OpCodes.Nop;
    concat.Operand = null;
});
Incompatible("truncated caller", (_, display) =>
{
    var code = display.Body.Instructions;
    while (code.Last().Operand is not MethodReference m || m.Name != "StartCoroutine") code.RemoveAt(code.Count - 1);
});
Incompatible("foreign branch into text append", (move, _) =>
{
    var code = move.Body.Instructions;
    var getter = code.Single(i => i.Operand is MethodReference m && m.Name == "get_text");
    var entry = code.First(i => i.OpCode == OpCodes.Switch);
    ((Instruction[])entry.Operand)[1] = getter;
});
Incompatible("foreign call in skipped presentation block", (move, _) =>
{
    var code = move.Body.Instructions;
    var play = code.First(i => i.Operand is MethodReference m && m.Name == "Play");
    var hook = new MethodReference("ExternalHook", move.Module.TypeSystem.Void, move.DeclaringType);
    move.Body.GetILProcessor().InsertAfter(play, Instruction.Create(OpCodes.Call, hook));
});
Console.WriteLine("PASS: real game round trip, buffered loops, callback order, duplicate and incompatible patch handling.");
Console.WriteLine($"PASS: {checks} assertions. Unity layout/audio are test doubles; no game process was launched.");
originalContext.Unload();
patchedContext.Unload();
