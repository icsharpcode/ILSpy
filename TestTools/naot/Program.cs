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

if (args.Length < 2)
{
	Console.Error.WriteLine("""
		usage: naot <command> <image> [args]
		  info     <image>                  module header, sections, recovery summary
		  dump     <image> <dir>            write methods, types, strings, fields as TSV and extract resources
		  disasm   <image> <name> [max]     annotated disassembly of the methods whose name contains <name>
		  score    <image> <unstripped>     compare recovered names with the symbols of an unstripped build
		""");
	return 2;
}

switch (args[0])
{
	case "info":
		Commands.Info(Recovery.Load(args[1]));
		return 0;
	case "dump":
		Commands.Dump(Recovery.Load(args[1]), args[2]);
		return 0;
	case "disasm":
		Commands.Disasm(Recovery.Load(args[1]), args[2], args.Length > 3 ? int.Parse(args[3]) : 5);
		return 0;
	case "unnamed":
		Commands.Unnamed(Recovery.Load(args[1]));
		return 0;
	case "score":
		Commands.Score(Recovery.Load(args[1]), Image.Load(args[2]));
		return 0;
	default:
		Console.Error.WriteLine("unknown command " + args[0]);
		return 2;
}
