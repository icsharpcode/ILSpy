// Copyright (c) 2026 Riv0Labs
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
using System.Collections.Generic;
using System.Threading.Tasks;

namespace ICSharpCode.Decompiler.Tests.TestCases.Correctness
{
	class LocalFunctions
	{
		static void Main()
		{
			SwitchCaseWithLambda(10, 1);
			SwitchCaseWithLambda(10, 2);
			SwitchCaseDirectCallStructClosure(20, 1);
			SwitchCaseAnonymousTypeCapture(30, 1);
			SwitchStringAndNullable("delta", 1);
			SwitchStringAndNullable("zeta", null);
			SwitchNestedLocalFunctions(40, 1);
			SwitchWithLoopAndTry(50, 1);
			SwitchSharedAcrossCases(60, 1);
			SwitchSharedAcrossCases(60, 3);
			SwitchSharedLabel(70, 2);
			SwitchIterator(5, 1);
			SwitchCollidingNames(80, 1);
			SwitchCollidingNames(80, 2);
			SwitchCollidingNames(80, 3);
			Console.WriteLine(SwitchReduceNestingDefault(90, 99));
			Console.WriteLine(SwitchInsideIf(true, 1, 100));
			SwitchUnbracedIfWithSharedLocal(true, 1, 130);
			SwitchUnbracedIfWithSharedLocal(true, 2, 130);
			GenericSwitchBox<string>.Run("box", 1);
			NestedSwitchWithLocal(1, 2, 140);
			_ = new SwitchCtor(1, 110);
			_ = new SwitchCtor(2, 110);
			_ = new SwitchCtor(3, 110);
#if NETCORE
			SwitchAsyncLocalFunction(120, 1).GetAwaiter().GetResult();
#endif
		}

		private static void Invoke(Action<Action<Action>> configure)
		{
			configure(a => a());
		}

		static void SwitchCaseWithLambda(int item, int condition)
		{
			switch (condition)
			{
				case 1:
				{
					int skull = item;
					void OptionSelected() => Console.WriteLine("Lambda:" + skull);
					Invoke(callback => callback(OptionSelected));
					break;
				}
				case 2:
					Console.WriteLine("Case2:" + item);
					break;
				case 3:
					Console.WriteLine("Case3:" + item);
					break;
			}
		}

		static void SwitchCaseDirectCallStructClosure(int item, int condition)
		{
			switch (condition)
			{
				case 1:
				{
					int skull = item;
					void Opt() => Console.WriteLine("Direct:" + skull);
					Opt();
					skull++;
					Opt();
					break;
				}
				case 2:
					Console.WriteLine(item);
					break;
				case 3:
					Console.WriteLine(item + 3);
					break;
			}
		}

		static void SwitchCaseAnonymousTypeCapture(int item, int condition)
		{
			switch (condition)
			{
				case 1:
				{
					var anon = new { Value = item * 2 };
					void PrintAnon() => Console.WriteLine("Anon:" + anon.Value);
					Invoke(cb => cb(PrintAnon));
					break;
				}
				case 2:
					Console.WriteLine(item);
					break;
				case 3:
					Console.WriteLine(item + 1);
					break;
			}
		}

		static void SwitchStringAndNullable(string key, int? n)
		{
			switch (key)
			{
				case "alpha":
					break;
				case "beta":
					break;
				case "gamma":
					break;
				case "delta":
				{
					string captured = key + ":matched";
					void Log() => Console.WriteLine(captured);
					Invoke(cb => cb(Log));
					break;
				}
				case "epsilon":
					break;
				case "zeta":
					break;
				case "eta":
					break;
				case "theta":
					break;
			}

			switch (n)
			{
				case null:
				{
					string msg = "null:" + key;
					void LogNull() => Console.WriteLine(msg);
					LogNull();
					break;
				}
				case 1:
				{
					int v = n.Value;
					void LogOne() => Console.WriteLine("one:" + v);
					Invoke(cb => cb(LogOne));
					break;
				}
			}
		}

		static void SwitchNestedLocalFunctions(int item, int condition)
		{
			switch (condition)
			{
				case 1:
				{
					int outer = item;
					void Outer()
					{
						int inner = outer + 5;
						void Inner() => Console.WriteLine("Nested:" + inner);
						Inner();
					}
					Invoke(cb => cb(Outer));
					break;
				}
				case 2:
					break;
				case 3:
					break;
			}
		}

		static void SwitchWithLoopAndTry(int item, int condition)
		{
			switch (condition)
			{
				case 1:
				{
					int skull = item;
					void Opt() => Console.WriteLine("LoopTry:" + skull);
					for (int i = 0; i < 2; i++)
					{
						skull += i;
						Opt();
					}
					try
					{
						Invoke(cb => cb(Opt));
					}
					catch (Exception)
					{
					}
					break;
				}
				case 2:
					break;
				case 3:
					break;
			}
		}

		static void SwitchSharedAcrossCases(int item, int condition)
		{
			int skull;
			switch (condition)
			{
				case 1:
					skull = item;
					void Opt() => Console.WriteLine("Shared:" + skull);
					Opt();
					goto case 2;
				case 2:
					skull = item + 1;
					Opt();
					break;
				case 3:
					Console.WriteLine("Shared3:" + item);
					break;
			}
		}

		static void SwitchSharedLabel(int item, int condition)
		{
			int x = item;
			switch (condition)
			{
				case 1:
					x += 1;
					goto shared;
				case 2:
					x += 2;
					goto shared;
				case 3:
					shared:
					{
						void Print() => Console.WriteLine("Label:" + x);
						Invoke(cb => cb(Print));
						break;
					}
			}
		}

		static void SwitchIterator(int count, int condition)
		{
			switch (condition)
			{
				case 1:
				{
					int start = count;
					IEnumerable<int> Gen()
					{
						for (int i = 0; i < 2; i++)
							yield return start + i;
					}
					foreach (int v in Gen())
						Console.WriteLine("Iter:" + v);
					break;
				}
				case 2:
					break;
				case 3:
					break;
			}
		}

		static void SwitchCollidingNames(int item, int condition)
		{
			switch (condition)
			{
				case 1:
				{
					int skull = item + 1;
					void Opt() => Console.WriteLine("C1:" + skull);
					Invoke(cb => cb(Opt));
					break;
				}
				case 2:
				{
					int skull = item + 2;
					void Opt() => Console.WriteLine("C2:" + skull);
					Opt();
					break;
				}
				case 3:
					Console.WriteLine("C3:" + item);
					break;
			}
		}

		static int SwitchReduceNestingDefault(int item, int condition)
		{
			switch (condition)
			{
				case 1:
					return 1;
				case 2:
					return 2;
				default:
				{
					int v = item + 3;
					int Calc() => v * 2;
					Invoke(cb => cb(() => Console.WriteLine("Default:" + Calc())));
					return Calc();
				}
			}
		}

		static int SwitchInsideIf(bool flag, int condition, int item)
		{
			if (flag)
			{
				int shared = item;
				switch (condition)
				{
					case 1:
						void Local() => Console.WriteLine("InIf:" + shared);
						if (item > 50)
							goto case 2;
						Local();
						break;
					case 2:
						shared += 5;
						Local();
						break;
					case 3:
						shared += 10;
						break;
				}
				return shared;
			}
			return -1;
		}

		static void SwitchUnbracedIfWithSharedLocal(bool flag, int condition, int item)
		{
			if (flag)
				switch (condition)
				{
					case 1:
						Shared(1);
						break;
					case 2:
						Shared(2);
						break;
					case 3:
						Console.WriteLine(item);
						break;
				}
			void Shared(int delta) => Console.WriteLine("UnbracedIf:" + (item + delta));
		}

		class GenericSwitchBox<T>
		{
			public static void Run(T item, int condition)
			{
				switch (condition)
				{
					case 1:
					{
						T captured = item;
						void Log<U>(U tag) => Console.WriteLine(tag + ":" + captured);
						Invoke(cb => cb(() => Log(42)));
						break;
					}
					case 2:
						Console.WriteLine("G2");
						break;
					case 3:
						Console.WriteLine("G3");
						break;
				}
			}
		}

		static void NestedSwitchWithLocal(int outer, int inner, int item)
		{
			switch (outer)
			{
				case 1:
					switch (inner)
					{
						case 1:
							Console.WriteLine(item);
							break;
						case 2:
						{
							int val = item + inner;
							void Show() => Console.WriteLine("NestedSwitch:" + val);
							Invoke(cb => cb(Show));
							break;
						}
						case 3:
							break;
					}
					break;
				case 2:
					break;
				case 3:
					break;
			}
		}

		class SwitchCtor
		{
			public SwitchCtor(int mode, int value)
			{
				switch (mode)
				{
					case 1:
						void NonCapturing() => Console.WriteLine("Ctor1");
						NonCapturing();
						break;
					case 2:
					{
						int captured = value;
						void Capturing() => Console.WriteLine("Ctor2:" + captured);
						Invoke(cb => cb(Capturing));
						break;
					}
					case 3:
						Console.WriteLine("Ctor3:" + value);
						break;
				}
			}
		}

#if NETCORE
		static async Task SwitchAsyncLocalFunction(int item, int condition)
		{
			switch (condition)
			{
				case 1:
				{
					int skull = item;
					async Task RunAsync()
					{
						await Task.Yield();
						Console.WriteLine("Async:" + skull);
					}
					await RunAsync();
					break;
				}
				case 2:
					break;
				case 3:
					break;
			}
		}
#endif
	}
}
