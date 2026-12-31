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
using System.IO;
using System.Text;

using AwesomeAssertions;

using ICSharpCode.ILSpy.AppEnv;

using NUnit.Framework;

namespace ICSharpCode.ILSpy.Tests;

[TestFixture]
public class SingleInstanceTests
{
	[Test]
	public void InstanceId_Option_Is_Parsed()
	{
		CommandLineArguments.Create(new[] { "--instanceid", "Foo" }).InstanceId.Should().Be("Foo");
	}

	[Test]
	public void InstanceId_Defaults_To_Null_When_Absent()
	{
		CommandLineArguments.Create(Array.Empty<string>()).InstanceId.Should().BeNull();
	}

	[Test]
	public void NewInstance_Option_Forces_SingleInstance_False()
	{
		// --newinstance is what disables single-instance for a single launch; lock in the mapping
		// now that a consumer finally reads CommandLineArguments.SingleInstance.
		CommandLineArguments.Create(new[] { "--newinstance" }).SingleInstance.Should().BeFalse();
		CommandLineArguments.Create(Array.Empty<string>()).SingleInstance.Should().BeNull();
	}

	[Test]
	public void GetInstanceName_Is_Deterministic_And_Contains_No_Path_Separators()
	{
		// The mutex/pipe namespace is derived from machine + user only -- no executable location --
		// so every launch of the same user shares one instance regardless of which exe path it came
		// from. The name feeds a Mutex/pipe identifier, so it must carry no path separators.
		var name = SingleInstance.GetInstanceName();

		name.Should().Be(SingleInstance.GetInstanceName());
		name.Should().StartWith("ILSpy.");
		name.Should().NotContain("/");
		name.Should().NotContain("\\");
	}

	[Test]
	public void ShouldReuse_When_No_Id_Requested()
	{
		// A launcher without --instanceid (Explorer "Open with", a plain CLI launch) reuses whatever
		// instance is running, regardless of that instance's identity.
		SingleInstance.ShouldReuse(null, null, "/opt/ilspy/ILSpy").Should().BeTrue();
		SingleInstance.ShouldReuse("", "launch-id", "/opt/ilspy/ILSpy").Should().BeTrue();
	}

	[Test]
	public void ShouldReuse_When_Requested_Id_Matches_Running_Launch_Id()
	{
		SingleInstance.ShouldReuse("Foo", "Foo", "/opt/ilspy/ILSpy").Should().BeTrue();
	}

	[Test]
	public void ShouldReuse_When_Requested_Id_Matches_Running_Executable_Path()
	{
		// The only-AddIn-installed case: VS requests its bundled exe path, and the running instance
		// was started WITHOUT an id (e.g. by a shell "Open with ILSpy" on that same exe). It must
		// still match, because the running instance reports the executable it actually is.
		SingleInstance.ShouldReuse("/opt/ilspy/ILSpy", null, "/opt/ilspy/ILSpy").Should().BeTrue();
	}

	[Test]
	public void ShouldReuse_False_When_Requested_Id_Matches_Neither()
	{
		SingleInstance.ShouldReuse("/opt/other/ILSpy", "Foo", "/opt/ilspy/ILSpy").Should().BeFalse();
	}

	static string CreateTempDirectory(params string[] fileNames)
	{
		string dir = Path.Combine(Path.GetTempPath(), "ILSpySingleInstance_" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(dir);
		foreach (string name in fileNames)
			File.WriteAllText(Path.Combine(dir, name), "");
		return dir;
	}

	static CommandLineArguments? Forward(CommandLineArguments args)
		=> SingleInstance.DeserializeRequest(SingleInstance.SerializeRequest(args), out _);

	[Test]
	public void Forward_Request_Carries_The_Expanded_Files_And_No_Pattern()
	{
		// The running instance has a working directory of its own, so the launching process
		// is the only one that can expand a relative pattern correctly.
		string dir = CreateTempDirectory("a.dll", "b.dll");
		try
		{
			var args = CommandLineArguments.Create(new[] { "*.dll", "nomatch*.exe", "--navigateto", "T:Foo", "--language", "IL", "--noactivate", "--instanceid", "Id" }, dir);
			byte[] request = SingleInstance.SerializeRequest(args);

			Encoding.UTF8.GetString(request).Should().NotContain("*.dll");
			var received = SingleInstance.DeserializeRequest(request, out string? requestedId);

			requestedId.Should().Be("Id");
			received.Should().NotBeNull();
			received!.AssembliesToLoad.Should().Equal(Path.Combine(dir, "a.dll"), Path.Combine(dir, "b.dll"));
			received.UnmatchedPatterns.Should().Equal(Path.Combine(dir, "nomatch*.exe"));
			received.PatternsExpanded.Should().BeTrue();
			received.NavigateTo.Should().Be("T:Foo");
			received.Language.Should().Be("IL");
			received.NoActivate.Should().BeTrue();
		}
		finally
		{
			Directory.Delete(dir, recursive: true);
		}
	}

	[Test]
	public void Forward_Request_Carries_Rejected_Patterns_With_Their_Reason()
	{
		var args = CommandLineArguments.Create(new[] { "*/../a.dll" }, Path.GetTempPath());

		var received = Forward(args);

		received!.RejectedPatterns.Should().Equal(args.RejectedPatterns);
		received.RejectedPatterns.Should().ContainSingle();
	}

	[Test]
	public void Receiver_Does_Not_Expand_A_Forwarded_File_Name()
	{
		// The test host runs in its output directory, which contains files that "*.dll"
		// would match if the receiving side expanded anything.
		Directory.GetFiles(Environment.CurrentDirectory, "*.dll").Should().NotBeEmpty();
		var args = new CommandLineArguments();
		args.AssembliesToLoad.Add("*.dll");

		Forward(args)!.AssembliesToLoad.Should().Equal("*.dll");
	}

	[Test]
	public void A_Matched_File_That_Looks_Like_An_Option_Arrives_As_A_File()
	{
		string dir = CreateTempDirectory("--config=evil.dll");
		try
		{
			var args = CommandLineArguments.Create(new[] { "*.dll" }, dir);

			var received = Forward(args);

			received!.AssembliesToLoad.Should().Equal(Path.Combine(dir, "--config=evil.dll"));
			received.ConfigFile.Should().BeNull();
		}
		finally
		{
			Directory.Delete(dir, recursive: true);
		}
	}

	[Test]
	public void A_Request_Without_A_File_List_Is_Declined()
	{
		// A message that only carries raw argument tokens has nothing this side may load:
		// declining lets the sender open its own window.
		byte[] request = Encoding.UTF8.GetBytes("{\"RequestedId\":null,\"Args\":[\"a.dll\"]}");

		SingleInstance.DeserializeRequest(request, out _).Should().BeNull();
	}
}
