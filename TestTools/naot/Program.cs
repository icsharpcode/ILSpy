// Copyright (c) 2026 Christoph Wille
//
// Permission is hereby granted, free of charge, to any person obtaining a copy of this software and associated documentation files (the "Software"), to deal in the Software
// without restriction, including without limitation the rights to use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of the Software, and to permit persons
// to whom the Software is furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in all copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR
// PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR
// OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.

using NativeAotRecovery;

if (args.Length == 1 && args[0] == "selftest")
{
	// The parts that can be checked without a binary; everything else is checked by "score".
	static void Check(bool ok, string what)
	{
		if (!ok)
			throw new InvalidOperationException("selftest failed: " + what);
	}
	Check((uint)TypeRecovery.NameHash("System.__Canon") == 0xfa9ffa5f, "name hash of System.__Canon");
	Check(Commands.StripArguments("System.Func`2<System.Int64,System.Collections.Generic.List`1<System.Int32>>") == "System.Func`2", "generic arguments are stripped");
	Check(Commands.StripArguments("Shapes.Program.<CountAsync>d__4") == "Shapes.Program.<CountAsync>d__4", "compiler-generated names are kept");
	Check(Commands.StripArguments("System.Collections.Generic.Dictionary`2.Entry<System.Int32,System.String>") == "System.Collections.Generic.Dictionary`2.Entry", "arguments of nested generic types are stripped");
	Console.WriteLine("selftest passed");
	return 0;
}
if (args.Length < 2)
{
	Console.Error.WriteLine("""
		usage: naot <command> <image> [args]
		  selftest                          checks that need no binary
		  info     <image>                  module header, sections, recovery summary
		  dump     <image> <dir> [donor]    write methods, types, strings, fields as TSV and extract resources
		  disasm   <image> <name> [donor]   annotated disassembly of the methods whose name contains <name>
		  emit     <image> <dir>            write the recovered declarations as ECMA-335 assemblies (no method bodies)
		  coverage <image> <il.dll>...      how much of the original IL assemblies is locatable in the image
		  score    <image> <unstripped> [donor]  compare recovered names with the symbols of an unstripped build
		""");
	return 2;
}

switch (args[0])
{
	case "info":
		Commands.Info(Recovery.Load(args[1]));
		return 0;
	case "dump":
		var recovery = Recovery.Load(args[1]);
		if (args.Length > 3)
			Console.WriteLine($"donor named {Donor.Apply(recovery, Image.Load(args[3]))} native functions");
		Commands.Dump(recovery, args[2]);
		return 0;
	case "disasm":
		var listed = Recovery.Load(args[1]);
		if (args.Length > 3)
			Donor.Apply(listed, Image.Load(args[3]));
		Commands.Disasm(listed, args[2], 5);
		return 0;
	case "emit":
		var emitter = new Emitter(Recovery.Load(args[1]));
		emitter.Run(args[2]);
		Console.WriteLine($"{args[2]}: {emitter.Assemblies} assemblies, {emitter.TypeCount} types, {emitter.MethodCount} methods, {emitter.MethodsWithCode} of them with a code address");
		return 0;
	case "coverage":
		Commands.Coverage(Recovery.Load(args[1]), args.Skip(2));
		return 0;
	case "score":
		var scored = Recovery.Load(args[1]);
		if (args.Length > 3)
			Console.WriteLine($"donor named {Donor.Apply(scored, Image.Load(args[3]))} native functions");
		Commands.Score(scored, Image.Load(args[2]));
		return 0;
	default:
		Console.Error.WriteLine("unknown command " + args[0]);
		return 2;
}
