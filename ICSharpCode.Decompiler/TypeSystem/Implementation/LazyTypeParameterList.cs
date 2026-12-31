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

using System;
using System.Collections;
using System.Collections.Generic;

using ICSharpCode.Decompiler.Util;

namespace ICSharpCode.Decompiler.TypeSystem.Implementation
{
	/// <summary>
	/// A list of type parameters that creates each entry when it is first requested.
	/// </summary>
	sealed class LazyTypeParameterList : IReadOnlyList<ITypeParameter>
	{
		readonly int count;
		readonly Func<int, ITypeParameter> create;
		ITypeParameter[] typeParameters;

		/// <param name="count">The number of type parameters in the list.</param>
		/// <param name="create">Creates the type parameter at the given index.</param>
		public LazyTypeParameterList(int count, Func<int, ITypeParameter> create)
		{
			this.count = count;
			this.create = create ?? throw new ArgumentNullException(nameof(create));
		}

		public int Count => count;

		public ITypeParameter this[int index] {
			get {
				if (index < 0 || index >= count)
					throw new ArgumentOutOfRangeException(nameof(index));
				var array = LazyInit.VolatileRead(ref typeParameters)
					?? LazyInit.GetOrSet(ref typeParameters, new ITypeParameter[count]);
				return LazyInit.VolatileRead(ref array[index])
					?? LazyInit.GetOrSet(ref array[index], create(index));
			}
		}

		public IEnumerator<ITypeParameter> GetEnumerator()
		{
			for (int i = 0; i < count; i++)
				yield return this[i];
		}

		IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
	}
}
