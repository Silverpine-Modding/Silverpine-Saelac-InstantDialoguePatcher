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
        if (assembly == null) throw new ArgumentNullException(nameof(assembly));

        TypeDefinition dialogBox = assembly.MainModule.Types.Single(type => type.Name == "DialogBox");
        MethodDefinition factory = dialogBox.Methods.Single(method =>
            method.Name == "AnimateText" && method.Parameters.Count == 4);
        CustomAttribute iterator = factory.CustomAttributes.Single(attribute =>
            attribute.AttributeType.FullName == "System.Runtime.CompilerServices.IteratorStateMachineAttribute");
        TypeDefinition stateMachine = ((TypeReference)iterator.ConstructorArguments[0].Value).Resolve();
        MethodDefinition moveNext = stateMachine.Methods.Single(method => method.Name == "MoveNext");
        var instructions = moveNext.Body.Instructions;

        // Validate every anchor before changing the method. In particular, do
        // not combine this patch with the earlier forced-instant implementation.
        Require(instructions.Count(instruction =>
            instruction.OpCode == OpCodes.Ldfld &&
            instruction.Operand is FieldReference field &&
            field.Name == "instant" && field.FieldType.FullName == "System.Boolean") == 3,
            "Expected the three original AnimateText instant checks.");

        Instruction autoPageSetter = instructions.Single(instruction =>
            Calls(instruction, "TMPro.TMP_Text", "set_pageToDisplay") &&
            instruction.Previous.OpCode == OpCodes.Ldfld &&
            instruction.Previous.Operand is FieldReference field && field.Name == "pageCount");
        Instruction advanceCharacter = autoPageSetter.Next;
        Instruction appendCharacter = instructions.TakeWhile(instruction => instruction != autoPageSetter)
            .Last(instruction => Calls(instruction, "TMPro.TMP_Text", "set_text"));
        Instruction presentationStart = appendCharacter.Next;

        // Both the ordinary-character path and the skipped '*' path arrive
        // here with an empty stack. The existing '<', '>', and '*' processing
        // stays in place; only the following timing/sound/page-following block
        // is bypassed. Keep the existing entry and stack-consuming condition
        // intact structurally so other branches still reach valid IL.
        Require(presentationStart.OpCode == OpCodes.Ldarg_0 &&
            presentationStart.Next.OpCode == OpCodes.Ldfld &&
            presentationStart.Next.Operand is FieldReference insideTag &&
            insideTag.Name.Contains("insideTag") &&
            ReferenceEquals(presentationStart.Next.Next.Operand, advanceCharacter),
            "Could not locate the original character presentation block.");

        var presentation = instructions.SkipWhile(instruction => instruction != presentationStart)
            .TakeWhile(instruction => instruction != advanceCharacter).ToList();
        Require(presentation.Count(instruction => instruction.OpCode == OpCodes.Newobj &&
            instruction.Operand is MethodReference method &&
            method.DeclaringType.FullName == "UnityEngine.WaitForSecondsRealtime") == 2 &&
            presentation.Count(instruction => Calls(instruction, "UnityEngine.AudioSource", "Play")) == 2,
            "Expected two character delays and two typing-sound sites.");

        Instruction loopBack = instructions.SkipWhile(instruction => instruction != advanceCharacter)
            .First(instruction => instruction.OpCode == OpCodes.Blt || instruction.OpCode == OpCodes.Blt_S);
        Require(loopBack.Operand is Instruction loopBody &&
            instructions.IndexOf(loopBody) < instructions.IndexOf(appendCharacter) &&
            loopBack.Next.OpCode == OpCodes.Ldarg_0 &&
            loopBack.Next.Next.Operand is FieldReference showButtons && showButtons.Name == "hideAndShowButtons",
            "Could not locate the character-loop completion point.");

        FieldDefinition owner = stateMachine.Fields.Single(field => field.FieldType.FullName == dialogBox.FullName);
        FieldDefinition textElement = dialogBox.Fields.Single(field => field.Name == "textElement");
        MethodReference setPage = (MethodReference)autoPageSetter.Operand;
        var forceMeshUpdate = new MethodReference("ForceMeshUpdate", assembly.MainModule.TypeSystem.Void,
            setPage.DeclaringType) { HasThis = true };
        forceMeshUpdate.Parameters.Add(new ParameterDefinition(assembly.MainModule.TypeSystem.Boolean));
        forceMeshUpdate.Parameters.Add(new ParameterDefinition(assembly.MainModule.TypeSystem.Boolean));

        Instruction presentationCondition = presentationStart.Next.Next;
        presentationCondition.OpCode = OpCodes.Pop;
        presentationCondition.Operand = null;
        instructions.Insert(instructions.IndexOf(presentationCondition) + 1,
            Instruction.Create(OpCodes.Br, advanceCharacter));

        // Only the normal character loop falls through here. The native
        // instant=true branch jumps directly to the existing completion code,
        // so signs/popups retain their literal text and acknowledgement waits.
        // Select page 1 and calculate pageCount before ShowButtons reads it.
        Instruction[] layout =
        {
            Instruction.Create(OpCodes.Ldarg_0),
            Instruction.Create(OpCodes.Ldfld, owner),
            Instruction.Create(OpCodes.Ldfld, textElement),
            Instruction.Create(OpCodes.Ldc_I4_1),
            Instruction.Create(OpCodes.Callvirt, setPage),
            Instruction.Create(OpCodes.Ldarg_0),
            Instruction.Create(OpCodes.Ldfld, owner),
            Instruction.Create(OpCodes.Ldfld, textElement),
            Instruction.Create(OpCodes.Ldc_I4_0),
            Instruction.Create(OpCodes.Ldc_I4_0),
            Instruction.Create(OpCodes.Callvirt, forceMeshUpdate)
        };
        int insertion = instructions.IndexOf(loopBack) + 1;
        foreach (Instruction instruction in layout) instructions.Insert(insertion++, instruction);

        // Inserting code can move a target beyond a short branch's byte range.
        foreach (Instruction instruction in instructions)
        {
            instruction.OpCode = instruction.OpCode.Code switch
            {
                Code.Br_S => OpCodes.Br,
                Code.Brfalse_S => OpCodes.Brfalse,
                Code.Brtrue_S => OpCodes.Brtrue,
                Code.Beq_S => OpCodes.Beq,
                Code.Bge_S => OpCodes.Bge,
                Code.Bge_Un_S => OpCodes.Bge_Un,
                Code.Bgt_S => OpCodes.Bgt,
                Code.Bgt_Un_S => OpCodes.Bgt_Un,
                Code.Ble_S => OpCodes.Ble,
                Code.Ble_Un_S => OpCodes.Ble_Un,
                Code.Blt_S => OpCodes.Blt,
                Code.Blt_Un_S => OpCodes.Blt_Un,
                Code.Bne_Un_S => OpCodes.Bne_Un,
                Code.Leave_S => OpCodes.Leave,
                _ => instruction.OpCode
            };
        }
    }

    private static bool Calls(Instruction instruction, string type, string name) =>
        (instruction.OpCode == OpCodes.Call || instruction.OpCode == OpCodes.Callvirt) &&
        instruction.Operand is MethodReference method && method.DeclaringType.FullName == type && method.Name == name;

    private static void Require(bool valid, string message)
    {
        if (!valid) throw new InvalidOperationException("InstantDialoguePatcher: " + message);
    }
}
