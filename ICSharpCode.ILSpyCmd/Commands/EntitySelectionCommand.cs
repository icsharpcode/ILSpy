// Copyright (c) 2026 Christoph Wille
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

using System.IO;

using ICSharpCode.Decompiler.Util;

namespace ICSharpCode.ILSpyCmd.Commands
{
	/// <summary>
	/// A request that shows code, and can be narrowed from the whole module to one type (--type)
	/// or to the member(s) a reference names (--member).
	/// </summary>
	abstract class EntitySelectionCommand : DecompilerCommand
	{
		public string TypeName { get; set; }

		public string MemberIdString { get; set; }

		public override string ValidateUsage()
		{
			if (base.ValidateUsage() is { } usageError)
				return usageError;
			if (MemberIdString != null && TypeName != null)
				return "The --type and --member options are mutually exclusive.";
			return null;
		}

		/// <summary>
		/// The type name comes from the command line and may contain path components, so it is
		/// cleaned up as a single file name to keep the output inside the output directory.
		/// </summary>
		protected string GetCodeOutputName(string fileName, string extension)
		{
			string inputName = string.IsNullOrEmpty(TypeName) ? Path.GetFileNameWithoutExtension(fileName) : TypeName;
			return PathUtilities.CleanUpFileName(inputName, extension);
		}
	}
}
