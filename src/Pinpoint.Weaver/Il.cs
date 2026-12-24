using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Pinpoint.Weaver;

/// <summary>What instructions do to the evaluation stack.</summary>
static class Il
{
    /// <summary>How many values an instruction takes off the stack.</summary>
    public static int Pops(Instruction at)
    {
        if (at.OpCode.FlowControl == FlowControl.Call && at.Operand is IMethodSignature called) return called.Parameters.Count + Extra(at, called);
        return at.OpCode.StackBehaviourPop switch
        {
            StackBehaviour.Pop0 => 0,
            StackBehaviour.Pop1 or StackBehaviour.Popi or StackBehaviour.Popref => 1,
            StackBehaviour.Popi_popi_popi or StackBehaviour.Popref_popi_popi or StackBehaviour.Popref_popi_popi8 or StackBehaviour.Popref_popi_popr4
                or StackBehaviour.Popref_popi_popr8 or StackBehaviour.Popref_popi_popref => 3,
            StackBehaviour.Varpop => 1,
            StackBehaviour.PopAll => int.MaxValue,
            _ => 2,
        };
    }

    /// <summary>What a call takes besides its arguments: the instance, or the function pointer.</summary>
    static int Extra(Instruction at, IMethodSignature called)
    {
        var instance = called.HasThis && at.OpCode.Code != Code.Newobj ? 1 : 0;
        return at.OpCode.Code == Code.Calli ? instance + 1 : instance;
    }

    /// <summary>How many values an instruction puts on the stack.</summary>
    public static int Pushes(Instruction at)
    {
        if (at.OpCode.FlowControl == FlowControl.Call && at.Operand is IMethodSignature called) return at.OpCode.Code == Code.Newobj || called.ReturnType.MetadataType != MetadataType.Void ? 1 : 0;
        return at.OpCode.StackBehaviourPush switch
        {
            StackBehaviour.Push0 => 0,
            StackBehaviour.Push1_push1 => 2,
            _ => 1,
        };
    }

    /// <summary>
    /// The instruction that takes the value <paramref name="from"/> leaves on the stack, or null when
    /// the code branches before one does.
    /// </summary>
    public static Instruction? Consumer(Instruction from)
    {
        var above = 0;
        for (var at = from.Next; at is not null; at = at.Next)
        {
            var pops = Pops(at);
            if (at.OpCode.Code == Code.Dup)
            {
                // Copies of the value are followed as if they were something above it.
                above++;
                continue;
            }
            if (pops > above) return at;
            if (at.OpCode.FlowControl is FlowControl.Branch or FlowControl.Cond_Branch or FlowControl.Return or FlowControl.Throw) return null;
            above += Pushes(at) - pops;
        }
        return null;
    }

    public static VariableDefinition? Variable(Instruction at, MethodBody body) => at.OpCode.Code switch
    {
        Code.Stloc_0 or Code.Stloc_1 or Code.Stloc_2 or Code.Stloc_3 => body.Variables[at.OpCode.Code - Code.Stloc_0],
        Code.Stloc or Code.Stloc_S => (VariableDefinition)at.Operand,
        _ => null,
    };
}
