using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace InstantDialoguePatcher;

public static class Patcher
{
    public static IEnumerable<string> TargetDLLs { get; } =
        new[] { "Assembly-CSharp.dll" };

    public static void Patch(AssemblyDefinition assembly)
    {
        TypeDefinition dialogBox = assembly.MainModule.Types.Single(
            type => type.Name == "DialogBox");
        TypeDefinition animateTextStateMachine = dialogBox.NestedTypes.Single(
            type => type.Name.Contains("AnimateText"));
        MethodDefinition moveNext = animateTextStateMachine.Methods.Single(
            method => method.Name == "MoveNext");

        List<Instruction> instantChecks = moveNext.Body.Instructions
            .Where(instruction =>
                instruction.OpCode == OpCodes.Ldfld &&
                instruction.Operand is FieldReference field &&
                field.Name == "instant" &&
                field.FieldType.FullName == "System.Boolean")
            .ToList();

        if (instantChecks.Count != 3)
        {
            throw new InvalidOperationException(
                $"InstantDialoguePatcher expected 3 instant checks, " +
                $"but found {instantChecks.Count}.");
        }

        // Keep check 1 false so Silverpine performs its normal rich-text and
        // speaker-name preprocessing. Force only check 2 true, which selects
        // full assignment instead of the per-character rendering loop. Keep
        // check 3 false so normal NPC-dialogue completion behavior is retained.
        Instruction renderModeCheck = instantChecks[1];
        renderModeCheck.OpCode = OpCodes.Pop;
        renderModeCheck.Operand = null;
        moveNext.Body.Instructions.Insert(
            moveNext.Body.Instructions.IndexOf(renderModeCheck) + 1,
            Instruction.Create(OpCodes.Ldc_I4_1));

        // TextMeshPro pages are one-based. The game's instant branch writes
        // zero; replace that constant with page one.
        Instruction pageSetter = moveNext.Body.Instructions.Single(
            instruction =>
                instruction.OpCode == OpCodes.Callvirt &&
                instruction.Operand is MethodReference called &&
                called.Name == "set_pageToDisplay" &&
                instruction.Previous?.OpCode == OpCodes.Ldc_I4_0);
        pageSetter.Previous.OpCode = OpCodes.Ldc_I4_1;

        // The game writes the formatted NPC name into textElement first, then
        // its stock instant branch replaces the field with only the sentence.
        // Concatenate the prepared prefix and complete sentence instead.
        Instruction instantTextSetter = moveNext.Body.Instructions
            .TakeWhile(instruction => instruction != pageSetter)
            .Last(instruction =>
                instruction.OpCode == OpCodes.Callvirt &&
                instruction.Operand is MethodReference called &&
                called.Name == "set_text");
        Instruction loadTextElement = instantTextSetter;
        while (loadTextElement.Previous != null &&
               !(loadTextElement.OpCode == OpCodes.Ldfld &&
                 loadTextElement.Operand is FieldReference loadedField &&
                 loadedField.Name == "textElement"))
        {
            loadTextElement = loadTextElement.Previous;
        }

        if (loadTextElement.Operand is not FieldReference textElementField ||
            textElementField.Name != "textElement")
        {
            throw new InvalidOperationException(
                "Could not locate instant branch textElement load.");
        }

        MethodReference getText = moveNext.Body.Instructions
            .Select(instruction => instruction.Operand)
            .OfType<MethodReference>()
            .First(method => method.Name == "get_text");
        MethodReference concat = assembly.MainModule.ImportReference(
            typeof(string).GetMethod(
                nameof(string.Concat),
                new[] { typeof(string), typeof(string) }));
        MethodReference replace = assembly.MainModule.ImportReference(
            typeof(string).GetMethod(
                nameof(string.Replace),
                new[] { typeof(string), typeof(string) }));

        int afterElementIndex =
            moveNext.Body.Instructions.IndexOf(loadTextElement) + 1;
        moveNext.Body.Instructions.Insert(
            afterElementIndex,
            Instruction.Create(OpCodes.Dup));
        moveNext.Body.Instructions.Insert(
            afterElementIndex + 1,
            Instruction.Create(OpCodes.Callvirt, getText));
        int beforeSetterIndex =
            moveNext.Body.Instructions.IndexOf(instantTextSetter);
        moveNext.Body.Instructions.Insert(
            beforeSetterIndex,
            Instruction.Create(OpCodes.Ldstr, "*"));
        moveNext.Body.Instructions.Insert(
            beforeSetterIndex + 1,
            Instruction.Create(OpCodes.Ldstr, ""));
        moveNext.Body.Instructions.Insert(
            beforeSetterIndex + 2,
            Instruction.Create(OpCodes.Callvirt, replace));
        moveNext.Body.Instructions.Insert(
            beforeSetterIndex + 3,
            Instruction.Create(OpCodes.Call, concat));

        // The original animated path gives TextMeshPro many frames to update
        // pageCount. The instant path must rebuild layout before ShowButtons
        // calls UpdateArrowButtons or both arrows appear disabled.
        var forceMeshUpdate = new MethodReference(
            "ForceMeshUpdate",
            assembly.MainModule.TypeSystem.Void,
            getText.DeclaringType)
        {
            HasThis = true
        };
        forceMeshUpdate.Parameters.Add(
            new ParameterDefinition(assembly.MainModule.TypeSystem.Boolean));
        forceMeshUpdate.Parameters.Add(
            new ParameterDefinition(assembly.MainModule.TypeSystem.Boolean));

        int afterSetterIndex =
            moveNext.Body.Instructions.IndexOf(instantTextSetter) + 1;
        moveNext.Body.Instructions.Insert(
            afterSetterIndex,
            Instruction.Create(OpCodes.Ldloc_1));
        moveNext.Body.Instructions.Insert(
            afterSetterIndex + 1,
            Instruction.Create(OpCodes.Ldfld, textElementField));
        moveNext.Body.Instructions.Insert(
            afterSetterIndex + 2,
            Instruction.Create(OpCodes.Ldc_I4_0));
        moveNext.Body.Instructions.Insert(
            afterSetterIndex + 3,
            Instruction.Create(OpCodes.Ldc_I4_0));
        moveNext.Body.Instructions.Insert(
            afterSetterIndex + 4,
            Instruction.Create(OpCodes.Callvirt, forceMeshUpdate));
    }
}
