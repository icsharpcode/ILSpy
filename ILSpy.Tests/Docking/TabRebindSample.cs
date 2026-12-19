// Copyright (c) 2026 Siegfried Pammer
//
// Permission is hereby granted, free of charge, to any person obtaining a copy of this
// software and associated documentation files (the "Software"), to deal in the Software
// without restriction, including without limitation the rights to use, copy, modify, merge,
// publish, distribute, sublicense, and/or sell copies of the Software, and to permit persons
// to whom the Software is furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in all copies or
// substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED,
// INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR
// PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR COPYRIGHT HOLDERS BE LIABLE
// FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR
// OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER
// DEALINGS IN THE SOFTWARE.

namespace ICSharpCode.ILSpy.Tests.TabRebinding;

/// <summary>
/// Members whose tree node label does not identify them across a rebuild of the assembly tree.
/// The type has a namespace of its own, so a tab on that namespace decompiles nothing else.
/// </summary>
public class TabRebindSample
{
	/// <summary>The label names the parameter type "dynamic" or "object", depending on the language version.</summary>
	public int Pick(dynamic value) => 1;

	/// <summary>Shares its label with the other overload: parameter types are printed by simple name.</summary>
	public int Start(System.Threading.Timer timer) => 2;

	/// <inheritdoc cref="Start(System.Threading.Timer)"/>
	public int Start(System.Timers.Timer timer) => 3;
}
