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

using System.Runtime.CompilerServices;

namespace Shapes;

public interface IShape
{
	string Name { get; }
	double Area();
}

public abstract class Shape : IShape
{
	protected readonly string label;
	public static int Created;

	protected Shape(string label)
	{
		this.label = label;
		Created++;
	}

	public abstract string Name { get; }
	public abstract double Area();
	public virtual string Describe() => $"{Name} '{label}' with area {Area():F2}";
}

public sealed class Circle : Shape
{
	readonly double radius;
	public Circle(string label, double radius) : base(label) => this.radius = radius;
	public override string Name => "circle";
	public override double Area() => Math.PI * radius * radius;
}

public sealed class Rectangle : Shape
{
	readonly double width, height;
	public Rectangle(string label, double width, double height) : base(label) => (this.width, this.height) = (width, height);
	public override string Name => "rectangle";
	public override double Area() => width * height;
	public override string Describe() => base.Describe() + $" ({width} x {height})";
}

public readonly record struct Point(int X, int Y)
{
	public Point Offset(int dx, int dy) => new(X + dx, Y + dy);
}

public enum Verbosity { Quiet, Normal, Loud }

public sealed class Registry<TKey, TValue> where TKey : notnull
{
	readonly Dictionary<TKey, List<TValue>> items = new();

	public void Add(TKey key, TValue value)
	{
		if (!items.TryGetValue(key, out var list))
			items[key] = list = new List<TValue>();
		list.Add(value);
	}

	public IEnumerable<TValue> Find(TKey key) => items.TryGetValue(key, out var list) ? list : Enumerable.Empty<TValue>();

	public int Count => items.Values.Sum(l => l.Count);
}

public sealed class InvalidShapeException : Exception
{
	public InvalidShapeException(string message) : base(message) { }
}

public static class Program
{
	const string SecretBanner = "shapes-demo: the quick brown fox";
	static readonly string[] Units = { "mm", "cm", "m" };

	[MethodImpl(MethodImplOptions.NoInlining)]
	static Shape Parse(string spec)
	{
		string[] parts = spec.Split(':');
		return parts[0] switch {
			"circle" => new Circle(parts[1], double.Parse(parts[2])),
			"rect" => new Rectangle(parts[1], double.Parse(parts[2]), double.Parse(parts[3])),
			_ => throw new InvalidShapeException("unknown shape kind: " + parts[0]),
		};
	}

	[MethodImpl(MethodImplOptions.NoInlining)]
	static double TotalArea(IEnumerable<IShape> shapes, Verbosity verbosity)
	{
		double total = 0;
		foreach (var shape in shapes)
		{
			if (verbosity == Verbosity.Loud)
				Console.WriteLine("adding " + shape.Name);
			total += shape.Area();
		}
		return total;
	}

	static async Task<int> CountAsync(Registry<string, Shape> registry)
	{
		await Task.Yield();
		return registry.Count;
	}

	public static int Main(string[] args)
	{
		Console.WriteLine(SecretBanner);
		var registry = new Registry<string, Shape>();
		var points = new Registry<int, Point>();
		try
		{
			foreach (string spec in args.Length > 0 ? args : new[] { "circle:a:1.5", "rect:b:2:3", "circle:c:0.5" })
			{
				var shape = Parse(spec);
				registry.Add(shape.Name, shape);
				points.Add(registry.Count, new Point(registry.Count, 2).Offset(1, 1));
			}
		}
		catch (InvalidShapeException ex)
		{
			Console.Error.WriteLine("error: " + ex.Message);
			return 1;
		}
		finally
		{
			Console.WriteLine($"created {Shape.Created} shapes, units {string.Join("/", Units)}");
		}
		foreach (var shape in registry.Find("circle").Concat(registry.Find("rectangle")))
			Console.WriteLine(shape.Describe());
		Console.WriteLine("total area: " + TotalArea(registry.Find("circle"), Verbosity.Normal));
		Console.WriteLine("count: " + CountAsync(registry).GetAwaiter().GetResult() + ", points: " + points.Count);
		return 0;
	}
}
