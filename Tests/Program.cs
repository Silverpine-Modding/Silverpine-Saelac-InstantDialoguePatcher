using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using InstantDialoguePatcher;
using Mono.Cecil;
using Mono.Cecil.Cil;

if (args.Length != 2) throw new ArgumentException("Expected <game-root> <local-DialogBox.cs>; use Tests/Run-Tests.ps1.");
string root = Path.GetFullPath(args[0]);
string project = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
string fixturePath = Path.Combine(project, "Tests", "Fixture", "bin", "Release", "net9.0", "NativeDialogueFixture.dll");
int checks = 0;
void Check(bool valid, string message)
{
    if (!valid) throw new Exception("FAIL: " + message);
    checks++;
}

string ExtractMethod(string source, string endMarker)
{
    int start = source.IndexOf("private IEnumerator AnimateText(", StringComparison.Ordinal);
    if (start < 0) throw new Exception("Could not find native coroutine source.");
    int end = source.IndexOf(endMarker, start, StringComparison.Ordinal);
    if (start < 0 || end < 0) throw new Exception("Could not extract native coroutine source.");
    return source[start..end].Replace("\r\n", "\n").Trim();
}
string exported = File.ReadAllText(Path.GetFullPath(args[1]));
string fixtureSource = File.ReadAllText(Path.Combine(project, "Tests", "Fixture", "NativeCoroutine.cs"));
Check(ExtractMethod(exported, "public async void SendInput()") == ExtractMethod(fixtureSource, "public static string Run("),
    "fixture contains the exact original AnimateText method");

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
JsonElement Run(MethodInfo method, string input, bool instant, string name, bool show) =>
    JsonSerializer.Deserialize<JsonElement>((string)method.Invoke(null, new object[] { input, instant, name, show })!);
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
    Check(after.GetProperty("Plays").GetInt32() == 0 && after.GetProperty("OneShots").GetInt32() == 0, "no burst of character sounds or extra notification");
    Check(after.GetProperty("Callbacks").GetInt32() == 1 && !after.GetProperty("Animating").GetBoolean(), "completion state and callback");
    if (input.Length > 100)
        Check(after.GetProperty("DownEnabled").GetBoolean() && after.GetProperty("CallbackPages").GetInt32() > 1, "page count ready before controls/callback");
}
Console.WriteLine("PASS: native NPC output matched for 14 cases (Lenora, rich text, emotes, gold sprite, languages, long text).");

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
string Instructions(MethodDefinition method) => string.Join("\n", method.Body.Instructions.Select(instruction => instruction.ToString()));
string beforeReapply = Instructions(gameMethod);
bool rejected = false;
try { Patcher.Patch(reread); } catch (InvalidOperationException) { rejected = true; }
Check(rejected && Instructions(gameMethod) == beforeReapply, "duplicate patch rejected before mutation");

using var incompatible = AssemblyDefinition.ReadAssembly(Path.Combine(root, "Silverpine_Data", "Managed", "Assembly-CSharp.dll"));
MethodDefinition incompatibleMethod = MoveNext(incompatible);
Instruction changed = incompatibleMethod.Body.Instructions.Last(instruction => instruction.OpCode == OpCodes.Newobj &&
    instruction.Operand is MethodReference method && method.DeclaringType.FullName == "UnityEngine.WaitForSecondsRealtime" &&
    instruction.Offset < 0x500);
changed.OpCode = OpCodes.Nop;
changed.Operand = null;
string beforeReject = Instructions(incompatibleMethod);
rejected = false;
try { Patcher.Patch(incompatible); } catch (InvalidOperationException) { rejected = true; }
Check(rejected && Instructions(incompatibleMethod) == beforeReject, "unexpected coroutine rejected without partial mutation");
Console.WriteLine("PASS: actual game patch/serialization, original instant checks, branch ranges, and compatibility guards.");
Console.WriteLine($"PASS: {checks} assertions. Unity layout/audio are test doubles; no game process was launched.");
originalContext.Unload();
patchedContext.Unload();
