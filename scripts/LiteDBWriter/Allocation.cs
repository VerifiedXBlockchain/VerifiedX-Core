using Mono.Cecil;
using Mono.Cecil.Cil;
using static Mono.Cecil.Cil.OpCodes;

internal static class Allocation
{
    private static Instruction CallTo(MethodDefinition method, string name) =>
        method.Body.Instructions.Single(i => i.Operand is MethodReference m && m.Name == name);

    // The two existing callers keep the snapshot's version. Only NewPage, while
    // holding the header, can request the current version of an empty page.
    public static void ReadFreeHead(TypeDefinition snapshot)
    {
        var module = snapshot.Module;
        var get = snapshot.Methods.Single(m => m.Name == "GetPage" && m.Parameters.Count == 4);
        var read = snapshot.Methods.Single(m => m.Name == "ReadPage");
        var callers = (from type in module.GetTypes()
                       from method in type.Methods where method.HasBody
                       from instruction in method.Body.Instructions
                       where instruction.Operand is GenericInstanceMethod target && target.ElementMethod == get
                       select (method, instruction)).ToList();
        if (callers.Count != 2) throw new InvalidDataException("Unexpected page readers.");
        foreach (var (method, instruction) in callers)
            method.Body.GetILProcessor().InsertBefore(instruction, Instruction.Create(Ldc_I4_0));

        var latest = new ParameterDefinition("latest", ParameterAttributes.None, module.TypeSystem.Boolean);
        get.Parameters.Add(latest);
        var version = new ParameterDefinition("version", ParameterAttributes.None, module.TypeSystem.Int32);
        read.Parameters.Add(version);
        var il = read.Body.GetILProcessor();
        var load = CallTo(read, "GetPageIndex").Previous.Previous;
        if (load.Operand is not FieldDefinition { Name: "_readVersion" } saved)
            throw new InvalidDataException("Expected the snapshot read version.");
        il.Remove(load.Previous);
        il.Replace(load, Instruction.Create(Ldarg, version));

        // Keep the local cache and this transaction's dirty pages ahead of the WAL.
        var call = CallTo(get, "ReadPage");
        il = get.Body.GetILProcessor();
        var current = Instruction.Create(Ldarg_0);
        il.InsertBefore(call, Instruction.Create(Ldarg, latest));
        il.InsertBefore(call, Instruction.Create(Brtrue, current));
        il.InsertBefore(call, Instruction.Create(Ldarg_0));
        il.InsertBefore(call, Instruction.Create(Ldfld, saved));
        il.InsertBefore(call, Instruction.Create(Br, call));
        il.InsertBefore(call, current);
        il.InsertBefore(call, Instruction.Create(Ldfld, snapshot.Fields.Single(f => f.Name == "_walIndex")));
        il.InsertBefore(call, Instruction.Create(Callvirt, (MethodReference)CallTo(snapshot.Methods.Single(m => m.IsConstructor), "get_CurrentReadVersion").Operand));

        var allocate = snapshot.Methods.Single(m => m.Name == "NewPage");
        il = allocate.Body.GetILProcessor();
        var take = CallTo(allocate, "GetPage");
        var from = new GenericInstanceMethod(get);
        from.GenericArguments.Add(((GenericInstanceMethod)take.Operand).GenericArguments.Single());
        foreach (var output in get.Parameters.Where(p => p.IsOut))
        {
            var local = new VariableDefinition(output.ParameterType.GetElementType());
            allocate.Body.Variables.Add(local);
            il.InsertBefore(take, Instruction.Create(Ldloca, local));
        }
        il.InsertBefore(take, Instruction.Create(Ldc_I4_1));
        take.Operand = from;
        var skip = allocate.Body.Instructions.Single(i => i.OpCode == Beq_S && i.Previous.OpCode == Ldc_I4_M1);
        skip.OpCode = Beq;

        // A zero-filled buffer is not a free page. Page zero is the header and
        // the end of the free list is uint.MaxValue, never zero.
        var next = CallTo(allocate, "set_FreeEmptyPageList");
        var ensure = allocate.Body.Instructions.Single(i => i.Operand is MethodReference { Name: "ENSURE", Parameters.Count: 2 });
        il.InsertBefore(next, Instruction.Create(Dup));
        il.InsertBefore(next, Instruction.Create(Ldc_I4_0));
        il.InsertBefore(next, Instruction.Create(Cgt_Un));
        il.InsertBefore(next, Instruction.Create(Ldstr, "an empty page cannot point to the header"));
        il.InsertBefore(next, Instruction.Create(OpCodes.Call, (MethodReference)ensure.Operand));
    }

    // A deletion publishes its pages in the shared header during PersistDirtyPages.
    // Keep allocations out until the matching WAL entries are visible, just as
    // ReturnNewPages does on rollback. Unrelated commits need no header lock.
    public static void Publish(MethodDefinition commit, MethodReference enter, MethodReference exit)
    {
        var il = commit.Body.GetILProcessor();
        var header = commit.DeclaringType.Fields.Single(f => f.Name == "_header");
        var held = new VariableDefinition(commit.Module.TypeSystem.Boolean);
        commit.Body.Variables.Add(held);
        commit.Body.InitLocals = true;
        var test = CallTo(commit, "get_HeaderChanged");
        var start = CallTo(commit, "ENSURE").Next;
        var after = CallTo(commit, "ConfirmTransaction").Next;
        var done = Instruction.Create(Leave, after);
        foreach (var i in commit.Body.Instructions.Where(i => i.Operand == after)) i.Operand = done;
        var first = Instruction.Create(Ldarg_0);
        il.InsertBefore(start, first);
        il.InsertBefore(start, Instruction.Create(Ldfld, (FieldReference)test.Previous.Operand));
        il.InsertBefore(start, Instruction.Create(Callvirt, (MethodReference)test.Operand));
        il.InsertBefore(start, Instruction.Create(Brfalse, start));
        il.InsertBefore(start, Instruction.Create(Ldarg_0));
        il.InsertBefore(start, Instruction.Create(Ldfld, header));
        il.InsertBefore(start, Instruction.Create(Ldloca, held));
        il.InsertBefore(start, Instruction.Create(OpCodes.Call, enter));
        il.InsertBefore(after, done);
        var cleanup = Instruction.Create(Ldloc, held);
        var end = Instruction.Create(Endfinally);
        il.InsertBefore(after, cleanup);
        il.InsertBefore(after, Instruction.Create(Brfalse, end));
        il.InsertBefore(after, Instruction.Create(Ldarg_0));
        il.InsertBefore(after, Instruction.Create(Ldfld, header));
        il.InsertBefore(after, Instruction.Create(OpCodes.Call, exit));
        il.InsertBefore(after, end);
        commit.Body.ExceptionHandlers.Insert(0, new ExceptionHandler(ExceptionHandlerType.Finally)
        {
            TryStart = first, TryEnd = cleanup, HandlerStart = cleanup, HandlerEnd = after
        });
    }
}
