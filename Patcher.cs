using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace InstantDialoguePatcher;

public static class Patcher
{
    public static IEnumerable<string> TargetDLLs { get; } = new[] { "Assembly-CSharp.dll" };

    public static void Patch(AssemblyDefinition assembly)
    {
        if (assembly == null) throw new ArgumentNullException(nameof(assembly));

        // BepInEx 5 discards ALL patches for an assembly if a preloader throws.
        // Work on detached bodies; publish both edits only after validation.
        try
        {
            var box = assembly.MainModule.GetType("DialogBox");
            Require(box != null, "DialogBox not found.");
            var factory = box!.Methods.Single(m => Matches(m, "AnimateText", "System.Collections.IEnumerator",
                "System.String", "System.Boolean", "System.Action", "System.Boolean"));
            var attribute = factory.CustomAttributes.Single(a =>
                a.AttributeType.FullName == "System.Runtime.CompilerServices.IteratorStateMachineAttribute");
            var iteratorType = (TypeReference)attribute.ConstructorArguments.Single().Value;
            var iterator = box.NestedTypes.Single(t => t.FullName == iteratorType.FullName);
            var move = iterator.Methods.Single(m => Matches(m, "MoveNext", "System.Boolean"));
            var display = box.Methods.Single(m => Matches(m, "DisplayText", "System.Void", "System.String",
                "System.Action`1<System.String>", "System.Collections.Generic.List`1<UpperButtonOption>", "System.Action"));

            var coroutine = CopyBody(move);
            var caller = CopyBody(display);
            BufferDialogue(coroutine);
            FixCallbackOrder(caller, factory);
            move.Body = coroutine;
            display.Body = caller;
        }
        // An unfamiliar assembly can also have unresolved metadata or truncated
        // instructions. Do not let a Cecil/parser error disable other preloaders.
        catch (Exception e) when (!(e is OutOfMemoryException))
        {
            Console.WriteLine("[InstantDialoguePatcher] Skipped (already patched or incompatible): " +
                e.GetType().Name + ": " + e.Message);
        }
    }

    private static void BufferDialogue(MethodBody body)
    {
        var code = body.Instructions;
        var module = body.Method.Module;
        var types = module.TypeSystem;
        // Always reference the target's core library, not the patcher's host runtime.
        var builder = new TypeReference("System.Text", "StringBuilder", module, types.CoreLibrary);
        var appendChar = Instance(builder, "Append", builder, types.Char);
        var appendString = Instance(builder, "Append", builder, types.String);
        var toString = Instance(builder, "ToString", types.String);
        var instant = code.Where(i => Field(i, Code.Ldfld, "instant", "System.Boolean") &&
            ((FieldReference)i.Operand).DeclaringType == body.Method.DeclaringType).ToArray();
        Require(instant.Length == 3 && instant[0].Next.OpCode == OpCodes.Brtrue &&
            instant[1].Next.OpCode == OpCodes.Brfalse && instant[2].Next.OpCode.FlowControl == FlowControl.Cond_Branch,
            "Expected the three original instant checks.");
        Require(!code.Any(i => Calls(i, Tmp, "ForceMeshUpdate")), "Dialogue layout already patched.");

        // The language-specific spacing stays native. The two extra regex passes
        // only choose a delay multiplier, which is never used without typing.
        var slow = code.Single(i => i.OpCode == OpCodes.Stfld && i.Operand is FieldReference f &&
            f.Name.StartsWith("<slowMode>", StringComparison.Ordinal) && f.FieldType.FullName == "System.Boolean");
        var spacing = code.Last(i => Calls(i, Tmp, "set_lineSpacing"));
        var timing = Range(spacing.Next, slow.Next);
        Require(slow.Next.Next == instant[0] && spacing.Next.OpCode == OpCodes.Ldarg_0 &&
            timing.Count(i => Calls(i, "System.Text.RegularExpressions.Regex", "IsMatch")) == 2 &&
            timing.All(i => i.OpCode.Code is Code.Ldarg_0 or Code.Ldfld or Code.Ldstr or Code.Brtrue or
                Code.Br or Code.Ldc_I4_1 || i == slow || Calls(i, "System.Text.RegularExpressions.Regex", "IsMatch")),
            "Unexpected slow-mode calculation.");
        ProtectRange(body, timing);
        foreach (var i in timing) Replace(i, OpCodes.Nop);
        Replace(timing[0], OpCodes.Br, slow.Next);

        // Null can arrive from another mod. Don't let Regex.IsMatch abort an
        // active NPC turn and strand its input controls. Never alter valid text.
        var input = code.Single(i => Field(i, Code.Ldfld, "text", "System.String") &&
            ((FieldReference)i.Operand).DeclaringType == body.Method.DeclaringType);
        Require(Field(input.Next, Code.Stfld, "text", "System.String"), "Unexpected text capture.");
        InsertAfter(body, input, Instruction.Create(OpCodes.Dup), Instruction.Create(OpCodes.Brtrue, input.Next),
            Instruction.Create(OpCodes.Pop), Instruction.Create(OpCodes.Ldstr, ""));

        BufferFormatting(body, instant[0].Next, builder, appendChar, appendString, toString);
        BufferPresentation(body, instant[1].Next, builder, appendChar, toString);
    }

    // Change the storage used by the original emote formatter, not its rules.
    // Its local is confined to this block and every branch still appends the
    // game's own chosen tag or character, including unmatched markers.
    private static void BufferFormatting(MethodBody body, Instruction skip, TypeReference builder,
        MethodReference appendChar, MethodReference appendString, MethodReference toString)
    {
        var section = Range(skip.Next, (Instruction)skip.Operand);
        ProtectRange(body, section);
        var init = section.Single(i => i.OpCode == OpCodes.Ldstr && Equals(i.Operand, ""));
        Require(init.Next.OpCode == OpCodes.Stloc && init.Next.Operand is VariableDefinition,
            "Unexpected formatting buffer.");
        var buffer = (VariableDefinition)init.Next.Operand;
        var refs = body.Instructions.Where(i => i.Operand == buffer).ToArray();
        var finish = refs.Last();
        Require(buffer.VariableType.FullName == "System.String" && refs.All(section.Contains) &&
            refs.All(i => i.OpCode == OpCodes.Ldloc || i.OpCode == OpCodes.Stloc) &&
            finish.OpCode == OpCodes.Ldloc && Field(finish.Next, Code.Stfld, "text", "System.String") &&
            finish.Next == section.Last(), "Formatter local is shared or has changed.");
        var loads = refs.Where(i => i.OpCode == OpCodes.Ldloc && i != finish).ToArray();
        Require(loads.Length == 4 && section.Count(i => Calls(i, "System.String", "Concat")) == 4 &&
            section.Count(i => Calls(i, "System.String", "Replace")) == 1, "Unexpected emote formatter.");
        foreach (var load in loads.Take(3))
        {
            var tag = load.Next;
            Require(tag.OpCode == OpCodes.Ldstr && Calls(tag.Next, "System.String", "Concat") &&
                ((MethodReference)tag.Next.Operand).Parameters.Count == 2, "Unexpected emote tag append.");
            var store = tag.Next.Next;
            if (store.OpCode == OpCodes.Br) store = (Instruction)store.Operand;
            Require(store.OpCode == OpCodes.Stloc && store.Operand == buffer, "Unexpected emote buffer store.");
            ProtectRange(body, Range(load, tag.Next.Next));
            Replace(tag.Next, OpCodes.Callvirt, appendString);
        }
        var last = loads.Last();
        var concat = section.Last(i => Calls(i, "System.String", "Concat"));
        Require(concat.Next.OpCode == OpCodes.Stloc && concat.Next.Operand == buffer,
            "Unexpected formatting character store.");
        var chars = Range(last.Next, concat);
        Require(chars.Count == 2 && chars[0].OpCode == OpCodes.Ldloca &&
            chars[0].Operand is VariableDefinition ch && ch.VariableType.FullName == "System.Char" &&
            Calls(chars[1], "System.Char", "ToString"), "Unexpected formatting character append.");
        ProtectRange(body, Range(last, concat.Next));
        Replace(chars[0], OpCodes.Ldloc, chars[0].Operand);
        Replace(chars[1], OpCodes.Nop);
        Replace(concat, OpCodes.Callvirt, appendChar);
        buffer.VariableType = builder;
        Replace(init, OpCodes.Newobj, Instance(builder, ".ctor", body.Method.Module.TypeSystem.Void));
        InsertAfter(body, finish, Instruction.Create(OpCodes.Callvirt, toString));
    }

    private const string Tmp = "TMPro.TMP_Text";

    private static void BufferPresentation(MethodBody body, Instruction normal, TypeReference builder,
        MethodReference appendChar, MethodReference toString)
    {
        var start = (Instruction)normal.Operand;
        var skip = start.Previous;
        Require(skip.OpCode == OpCodes.Br && Calls(skip.Previous, Tmp, "set_pageToDisplay") &&
            start.OpCode == OpCodes.Ldarg_0, "Unexpected instant popup branch.");
        var loop = Range(start, (Instruction)skip.Operand);
        var tail = loop.Last();
        var setter = loop.Single(i => Calls(i, Tmp, "set_text"));
        var get = loop.Single(i => Calls(i, Tmp, "get_text"));
        var page = loop.Single(i => Calls(i, Tmp, "set_pageToDisplay"));
        var append = get.Previous.Previous.Previous;
        Require(tail.OpCode == OpCodes.Blt && tail.Next.OpCode == OpCodes.Ldarg_0 &&
            Field(tail.Next.Next, Code.Ldfld, "hideAndShowButtons", "System.Boolean") &&
            Field(page.Previous, Code.Ldfld, "pageCount", "System.Int32") &&
            setter.Next.OpCode == OpCodes.Ldarg_0 && setter.Next.Next.OpCode == OpCodes.Ldfld &&
            setter.Next.Next.Operand is FieldReference flag && flag.Name.StartsWith("<insideTag>", StringComparison.Ordinal) &&
            setter.Next.Next.Next.OpCode == OpCodes.Brtrue && setter.Next.Next.Next.Operand == page.Next &&
            append.OpCode == OpCodes.Ldloc && append.Operand is VariableDefinition owner &&
            owner.VariableType.FullName == "DialogBox" && Field(append.Next, Code.Ldfld, "textElement", "TMPro.TextMeshProUGUI") &&
            get.Previous.OpCode == OpCodes.Dup && append.Previous.OpCode == OpCodes.Br &&
            append.Previous.Operand == setter.Next && loop.Any(i => i.OpCode == OpCodes.Bne_Un && i.Operand == append),
            "Unexpected character loop, marker branch or pagination.");
        var presentation = Range(setter.Next, page.Next);
        // A different preloader may have added a callback inside the block
        // we bypass. Never silently suppress it along with the typing delays.
        Require(presentation.Where(i => i.OpCode.FlowControl == FlowControl.Call).All(i =>
            Calls(i, "System.Linq.Enumerable", "Any") || Calls(i, "UnityEngine.AudioSource", "Play") ||
            Calls(i, "UnityEngine.Input", "get_anyKey") || Calls(i, Tmp, "get_textInfo") || i == page ||
            (i.OpCode == OpCodes.Newobj && i.Operand is MethodReference ctor &&
                ctor.DeclaringType.FullName is "UnityEngine.WaitForSecondsRealtime" or
                    "System.Func`2<System.Char,System.Boolean>")), "Unexpected call in the typing block.");
        Require(presentation.Count(i => i.OpCode == OpCodes.Newobj && i.Operand is MethodReference method &&
            method.DeclaringType.FullName == "UnityEngine.WaitForSecondsRealtime") == 2 &&
            presentation.Count(i => Calls(i, "UnityEngine.AudioSource", "Play")) == 2,
            "Expected both character delays and typing sounds.");
        var concat = setter.Previous;
        Require(Calls(concat, "System.String", "Concat"), "Unexpected character concatenation.");
        var load = get.Next;
        var field = load.Next;
        Require(load.OpCode == OpCodes.Ldloc && field.OpCode == OpCodes.Ldflda &&
            field.Operand is FieldReference f && f.FieldType.FullName == "System.Char" &&
            Calls(field.Next, "System.Char", "ToString") && field.Next.Next == concat,
            "Unexpected display character append.");
        var allocate = (Instruction)tail.Operand;
        Require(allocate.OpCode == OpCodes.Newobj && allocate.Operand is MethodReference ctor &&
            ctor.Parameters.Count == 0 && ctor.DeclaringType.FullName == ((FieldReference)field.Operand).DeclaringType.FullName &&
            allocate.Next.OpCode == OpCodes.Stloc && allocate.Next.Operand == load.Operand &&
            allocate.Next.Next.OpCode == OpCodes.Ldloc && allocate.Next.Next.Operand == load.Operand &&
            loop.IndexOf(allocate) > 0 && loop.IndexOf(allocate) < loop.IndexOf(append) &&
            loop.IndexOf(setter) < loop.IndexOf(page) && loop.IndexOf(page) < loop.IndexOf(tail),
            "Unexpected character capture or loop order.");

        // A single closure suffices: its only consumers outside the native
        // character checks are predicates in the now-skipped presentation block.
        // Preserve the original skip-'*' branch; only redirect the append path.
        var writes = Range(append, setter.Next);
        ProtectRange(body, writes);
        ProtectRange(body, Range(allocate, allocate.Next.Next));
        ProtectRange(body, Range(setter.Next, setter.Next.Next.Next.Next));
        // The native resumption states only exist for the two waits we skip.
        // Prevent stale state numbers from entering a loop with no local buffer.
        var states = (Instruction[])body.Instructions.Single(i => i.OpCode == OpCodes.Switch).Operand;
        var resumes = states.Where(presentation.Contains).ToArray();
        Require(resumes.Length == 2 && resumes.All(i => i.OpCode == OpCodes.Ldarg_0 &&
            i.Next.OpCode == OpCodes.Ldc_I4_M1 && Field(i.Next.Next, Code.Stfld, "<>1__state", "System.Int32")),
            "Unexpected typing resumption points.");
        var exit = body.Instructions.Single(i => i.OpCode == OpCodes.Switch).Next;
        Require(exit.OpCode == OpCodes.Ldc_I4_0 && exit.Next.OpCode == OpCodes.Ret, "Unexpected iterator exit.");
        for (int i = 0; i < states.Length; i++)
            if (presentation.Contains(states[i])) states[i] = exit;
        ProtectRange(body, loop);
        var buffer = new VariableDefinition(builder);
        body.Variables.Add(buffer);
        var box = (VariableDefinition)append.Operand;
        var element = (FieldReference)append.Next.Operand;
        var types = body.Method.Module.TypeSystem;
        var tmp = ((MethodReference)setter.Operand).DeclaringType;
        var layout = Instance(tmp, "ForceMeshUpdate", types.Void, types.Boolean, types.Boolean);
        Replace(start, OpCodes.Ldloc, box);
        InsertAfter(body, start,
            Instruction.Create(OpCodes.Ldfld, element),
            Instruction.Create(OpCodes.Callvirt, (MethodReference)get.Operand),
            Instruction.Create(OpCodes.Newobj, Instance(builder, ".ctor", types.Void, types.String)),
            Instruction.Create(OpCodes.Stloc, buffer),
            Instruction.Create(OpCodes.Newobj, (MethodReference)allocate.Operand),
            Instruction.Create(OpCodes.Stloc, (VariableDefinition)load.Operand),
            Instruction.Create(OpCodes.Ldarg_0));
        tail.Operand = allocate.Next.Next;
        Replace(allocate, OpCodes.Nop);
        Replace(allocate.Next, OpCodes.Nop);
        var output = (MethodReference)setter.Operand;
        var character = (FieldReference)field.Operand;
        var capture = (VariableDefinition)load.Operand;
        foreach (var i in writes) Replace(i, OpCodes.Nop);
        Replace(writes[0], OpCodes.Ldloc, buffer);
        Replace(writes[1], OpCodes.Ldloc, capture);
        Replace(writes[2], OpCodes.Ldfld, character);
        Replace(writes[3], OpCodes.Callvirt, appendChar);
        Replace(writes[4], OpCodes.Pop);
        Replace(setter.Next, OpCodes.Br, page.Next);
        Replace(setter.Next.Next, OpCodes.Nop);
        Replace(setter.Next.Next.Next, OpCodes.Nop);

        // Only the NPC loop falls through. The popup branch retains its
        // original target, text, notification and acknowledgement sequence.
        InsertAfter(body, tail,
            Instruction.Create(OpCodes.Ldloc, box),
            Instruction.Create(OpCodes.Ldfld, element),
            Instruction.Create(OpCodes.Dup),
            Instruction.Create(OpCodes.Ldloc, buffer),
            Instruction.Create(OpCodes.Callvirt, toString),
            Instruction.Create(OpCodes.Callvirt, output),
            Instruction.Create(OpCodes.Dup),
            Instruction.Create(OpCodes.Ldc_I4_1),
            Instruction.Create(OpCodes.Callvirt, (MethodReference)page.Operand),
            Instruction.Create(OpCodes.Ldc_I4_1), // refresh an initialized but temporarily inactive label too
            Instruction.Create(OpCodes.Ldc_I4_0),
            Instruction.Create(OpCodes.Callvirt, layout));
    }

    private static void FixCallbackOrder(MethodBody caller, MethodDefinition factory)
    {
        // StartCoroutine executes the first MoveNext synchronously. A completion
        // callback can replace the input handler or even open another dialog.
        var code = caller.Instructions;
        var call = code.Single(i => i.OpCode == OpCodes.Call && i.Operand == factory);
        Require(code.IndexOf(call) == code.Count - 7, "Unexpected DisplayText tail.");
        var store = call.Next.Next;
        var input = store.Next.Next.Next;
        var before = code.Single(i => Field(i, Code.Stfld, "isAnimatingText", "System.Boolean"));
        Require(Calls(call.Next, "UnityEngine.MonoBehaviour", "StartCoroutine") &&
            Field(store, Code.Stfld, "animateTextCoroutine", "UnityEngine.Coroutine") &&
            store.Next.OpCode == OpCodes.Ldarg_0 && store.Next.Next.OpCode == OpCodes.Ldarg_2 &&
            Field(input, Code.Stfld, "inputCallback", "System.Action`1<System.String>") &&
            input.Next.OpCode == OpCodes.Ret && before.Next.OpCode == OpCodes.Ldarg_0 &&
            code.IndexOf(before) < code.IndexOf(call) && code.Count(i => i.Operand == store.Operand &&
                i.OpCode == OpCodes.Stfld) == 1, "Unexpected DisplayText callback order.");
        ProtectRange(caller, Range(before, input.Next));
        var handle = (FieldReference)store.Operand;
        InsertAfter(caller, before, Instruction.Create(OpCodes.Ldarg_0), Instruction.Create(OpCodes.Ldarg_2),
            Instruction.Create(OpCodes.Stfld, (FieldReference)input.Operand), Instruction.Create(OpCodes.Ldarg_0),
            Instruction.Create(OpCodes.Ldnull), Instruction.Create(OpCodes.Stfld, handle));
        // Stack after StartCoroutine: [box, returned handle]. Preserve any
        // handle installed during the callback instead of overwriting it.
        var done = input.Next;
        Replace(store.Next, OpCodes.Pop);
        Replace(store.Next.Next, OpCodes.Pop);
        Replace(input, OpCodes.Nop);
        InsertAfter(caller, call.Next, Instruction.Create(OpCodes.Ldarg_0),
            Instruction.Create(OpCodes.Ldfld, handle), Instruction.Create(OpCodes.Brtrue, store.Next));
        InsertAfter(caller, store, Instruction.Create(OpCodes.Br, done));
    }

    // Branches into rewritten sequences may expect a different stack or skip
    // initialization. Allow entry at the first instruction and internal branches.
    private static void ProtectRange(MethodBody body, List<Instruction> block)
    {
        var interior = new HashSet<Instruction>(block.Skip(1));
        foreach (var i in body.Instructions)
        {
            if (i == block[0] || interior.Contains(i)) continue;
            if (i.Operand is Instruction target && interior.Contains(target) ||
                i.Operand is Instruction[] targets && targets.Any(interior.Contains))
                throw new InvalidOperationException("Unexpected branch into a rewritten instruction range.");
        }
    }

    private static MethodReference Instance(TypeReference owner, string name, TypeReference result,
        params TypeReference[] args)
    {
        var method = new MethodReference(name, result, owner) { HasThis = true };
        foreach (var arg in args) method.Parameters.Add(new ParameterDefinition(arg));
        return method;
    }

    private static bool Matches(MethodDefinition m, string name, string result, params string[] args) =>
        m.Name == name && m.HasThis && m.ReturnType.FullName == result &&
        m.Parameters.Select(p => p.ParameterType.FullName).SequenceEqual(args);

    private static bool Calls(Instruction i, string type, string name) =>
        (i.OpCode == OpCodes.Call || i.OpCode == OpCodes.Callvirt) &&
        i.Operand is MethodReference m && m.DeclaringType.FullName == type && m.Name == name;

    private static bool Field(Instruction i, Code code, string name, string type) =>
        i.OpCode.Code == code && i.Operand is FieldReference f && f.Name == name && f.FieldType.FullName == type;

    private static List<Instruction> Range(Instruction start, Instruction end)
    {
        var result = new List<Instruction>();
        for (var i = start; i != end; i = i.Next)
        {
            if (i == null) throw new InvalidOperationException("Unexpected instruction order.");
            result.Add(i);
        }
        return result;
    }

    private static void InsertAfter(MethodBody body, Instruction anchor, params Instruction[] additions)
    {
        int index = body.Instructions.IndexOf(anchor) + 1;
        foreach (var i in additions) body.Instructions.Insert(index++, i);
    }

    private static void Replace(Instruction i, OpCode op, object? operand = null)
    {
        i.OpCode = op;
        i.Operand = operand;
    }

    private static void Require(bool valid, string message)
    {
        if (!valid) throw new InvalidOperationException(message);
    }

    // Copy instructions, locals and all branch/switch destinations. In particular
    // no switch array or formatter variable is shared with the original body.
    private static MethodBody CopyBody(MethodDefinition method)
    {
        Require(method.HasBody && !method.Body.HasExceptionHandlers && !method.DebugInformation.HasSequencePoints,
            "Unexpected protected or debug method body: " + method.Name);
        var original = method.Body;
        var copy = new MethodBody(method) { InitLocals = original.InitLocals, MaxStackSize = original.MaxStackSize };
        foreach (var v in original.Variables) copy.Variables.Add(new VariableDefinition(v.VariableType));
        var map = new Dictionary<Instruction, Instruction>();
        foreach (var i in original.Instructions)
        {
            var clone = Instruction.Create(OpCodes.Nop);
            copy.Instructions.Add(clone);
            map.Add(i, clone);
        }
        foreach (var i in original.Instructions)
        {
            object operand = i.Operand switch
            {
                Instruction target => map[target],
                Instruction[] targets => targets.Select(t => map[t]).ToArray(),
                VariableDefinition local => copy.Variables[local.Index],
                _ => i.Operand
            };
            // Normalize local macros and widen short branches before inserting IL.
            Code code = i.OpCode.Code;
            if (code >= Code.Ldloc_0 && code <= Code.Ldloc_3)
                Replace(map[i], OpCodes.Ldloc, copy.Variables[code - Code.Ldloc_0]);
            else if (code >= Code.Stloc_0 && code <= Code.Stloc_3)
                Replace(map[i], OpCodes.Stloc, copy.Variables[code - Code.Stloc_0]);
            else
                Replace(map[i], code switch
                {
                    Code.Ldloc_S => OpCodes.Ldloc, Code.Stloc_S => OpCodes.Stloc, Code.Ldloca_S => OpCodes.Ldloca,
                    Code.Br_S => OpCodes.Br, Code.Brfalse_S => OpCodes.Brfalse, Code.Brtrue_S => OpCodes.Brtrue,
                    Code.Beq_S => OpCodes.Beq, Code.Bge_S => OpCodes.Bge, Code.Bge_Un_S => OpCodes.Bge_Un,
                    Code.Bgt_S => OpCodes.Bgt, Code.Bgt_Un_S => OpCodes.Bgt_Un, Code.Ble_S => OpCodes.Ble,
                    Code.Ble_Un_S => OpCodes.Ble_Un, Code.Blt_S => OpCodes.Blt, Code.Blt_Un_S => OpCodes.Blt_Un,
                    Code.Bne_Un_S => OpCodes.Bne_Un, Code.Leave_S => OpCodes.Leave, _ => i.OpCode
                }, operand);
        }
        return copy;
    }
}
