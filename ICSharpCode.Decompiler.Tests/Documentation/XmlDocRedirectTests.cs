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
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;

using ICSharpCode.Decompiler.Documentation;
using ICSharpCode.Decompiler.Metadata;

using NUnit.Framework;

namespace ICSharpCode.Decompiler.Tests.Documentation;

[TestFixture]
public class XmlDocRedirectTests
{
	[TestCase(false, TestName = "IgnoresRelativeRedirectFromAssemblySidecar")]
	[TestCase(true, TestName = "IgnoresAbsoluteRedirectFromAssemblySidecar")]
	public void IgnoresRedirectFromAssemblySidecar(bool useAbsolutePath)
	{
		string tempDir = Path.Combine(Path.GetTempPath(), "XmlDocRedirect_" + Guid.NewGuid().ToString("N"));
		string assemblyDir = Path.Combine(tempDir, "assembly");
		string victimDir = Path.Combine(tempDir, "victim");
		Directory.CreateDirectory(assemblyDir);
		Directory.CreateDirectory(victimDir);
		string sidecarPath = Path.Combine(assemblyDir, "Evil.xml");
		string victimPath = Path.Combine(victimDir, "Acme.Billing.xml");
		string redirect = useAbsolutePath ? victimPath : Path.Combine("..", "victim", "Acme.Billing.xml");
		File.WriteAllText(sidecarPath, $"<doc redirect=\"{redirect}\" />");
		File.WriteAllText(victimPath, """
			<doc>
				<members>
					<member name="T:Acme.Billing.LicenseServer">
						<summary>Internal documentation marker.</summary>
					</member>
				</members>
			</doc>
			""");
		try
		{
			var provider = new XmlDocumentationProvider(sidecarPath);

			Assert.That(provider.GetDocumentation("T:Acme.Billing.LicenseServer"), Is.Null);
		}
		finally
		{
			Directory.Delete(tempDir, recursive: true);
		}
	}

	[Test]
	public void DoesNotOpenUncRedirectFromAssemblySidecar()
	{
		const string sidecarPath = "Evil.xml";
		const string uncTarget = @"\\attacker.invalid\share\docs.xml";
		int openCount = 0;
		var provider = new XmlDocumentationProvider(sidecarPath, path => {
			Assert.That(path, Is.EqualTo(sidecarPath), "A redirect must not be opened.");
			openCount++;
			return new MemoryStream(System.Text.Encoding.UTF8.GetBytes(
				$"<doc redirect=\"{uncTarget}\" />"));
		});

		Assert.That(provider.GetDocumentation("T:Example"), Is.Null);
		Assert.That(openCount, Is.GreaterThanOrEqualTo(1));
	}

	[Test]
	public void DoesNotOpenExistingRedirectTargetFromCallbackSidecar()
	{
		// The target exists and lies in the sidecar's own directory, so a redirect that was
		// followed would be accepted and opened through the callback.
		string tempDir = Path.Combine(Path.GetTempPath(), "XmlDocRedirect_" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(tempDir);
		string sidecarPath = Path.Combine(tempDir, "Evil.xml");
		File.WriteAllText(sidecarPath, "<doc redirect=\"Reference.xml\" />");
		File.WriteAllText(Path.Combine(tempDir, "Reference.xml"), """
			<doc>
				<members>
					<member name="T:Acme.Billing.LicenseServer">
						<summary>Internal documentation marker.</summary>
					</member>
				</members>
			</doc>
			""");
		try
		{
			var openedPaths = new List<string>();
			var provider = new XmlDocumentationProvider(sidecarPath, path => {
				openedPaths.Add(path);
				return File.OpenRead(path);
			});

			Assert.That(provider.GetDocumentation("T:Acme.Billing.LicenseServer"), Is.Null);
			Assert.That(openedPaths, Is.Not.Empty.And.All.EqualTo(sidecarPath));
		}
		finally
		{
			Directory.Delete(tempDir, recursive: true);
		}
	}

	[Test]
	public void LoadDocumentationIgnoresRedirectNextToAssemblyOutsideFrameworkDirectories()
	{
		string tempDir = Path.Combine(Path.GetTempPath(), "XmlDocRedirect_" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(tempDir);
		File.WriteAllText(Path.Combine(tempDir, "Evil.xml"), "<doc redirect=\"Reference.xml\" />");
		File.WriteAllText(Path.Combine(tempDir, "Reference.xml"), """
			<doc>
				<members>
					<member name="T:Acme.Billing.LicenseServer">
						<summary>Internal documentation marker.</summary>
					</member>
				</members>
			</doc>
			""");
		try
		{
			using var module = new PEFile(Path.Combine(tempDir, "Evil.dll"),
				File.OpenRead(typeof(XmlDocRedirectTests).Assembly.Location));

			var provider = XmlDocLoader.LoadDocumentation(module);

			Assert.That(provider, Is.Not.Null);
			Assert.That(provider.GetDocumentation("T:Acme.Billing.LicenseServer"), Is.Null);
		}
		finally
		{
			Directory.Delete(tempDir, recursive: true);
		}
	}

	[Test]
	public void OnlyFilesInFrameworkDirectoriesAreFrameworkDocumentation()
	{
		// The .NET Framework 4.0 to 4.6.1 reference-assembly folders hold redirect stubs, so
		// documentation found next to an assembly may redirect when that location is one of
		// the framework directories.
		string runtimeDirectory = RuntimeEnvironment.GetRuntimeDirectory();

		Assert.That(XmlDocumentationProvider.IsInFrameworkDirectory(Path.Combine(runtimeDirectory, "System.Runtime.xml")), Is.True);
		Assert.That(XmlDocumentationProvider.IsInFrameworkDirectory(Path.Combine(Path.GetTempPath(), "System.Runtime.xml")), Is.False);
	}

	[Test]
	public void FollowsRedirectWithinTrustedDocumentationDirectory()
	{
		string tempDir = Path.Combine(Path.GetTempPath(), "XmlDocRedirect_" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(tempDir);
		string sidecarPath = Path.Combine(tempDir, "Stub.xml");
		string targetPath = Path.Combine(tempDir, "Reference.xml");
		File.WriteAllText(sidecarPath, "<doc redirect=\"Reference.xml\" />");
		File.WriteAllText(targetPath, """
			<doc>
				<members>
					<member name="T:Acme.Billing.LicenseServer">
						<summary>Framework reference documentation.</summary>
					</member>
				</members>
			</doc>
			""");
		try
		{
			var provider = new XmlDocumentationProvider(sidecarPath, allowRedirection: true);

			Assert.That(provider.GetDocumentation("T:Acme.Billing.LicenseServer"),
				Does.Contain("Framework reference documentation."));
		}
		finally
		{
			Directory.Delete(tempDir, recursive: true);
		}
	}

	[Test]
	public void IgnoresUncRedirectIntoTrustedDocumentationDirectory()
	{
		string tempDir = Path.Combine(Path.GetTempPath(), "XmlDocRedirect_" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(tempDir);
		string sidecarPath = Path.Combine(tempDir, "Stub.xml");
		string targetPath = Path.Combine(tempDir, "Reference.xml");
		// Both forms name targetPath through a network-path prefix: \\localhost\C$\... on Windows,
		// //tmp/... on Unix, which Path.GetFullPath collapses back into the trusted directory.
		string redirect = Path.DirectorySeparatorChar == '\\'
			? @"\\localhost\" + targetPath.Replace(":", "$")
			: "/" + targetPath;
		File.WriteAllText(sidecarPath, $"<doc redirect=\"{redirect}\" />");
		File.WriteAllText(targetPath, """
			<doc>
				<members>
					<member name="T:Acme.Billing.LicenseServer">
						<summary>Framework reference documentation.</summary>
					</member>
				</members>
			</doc>
			""");
		try
		{
			var provider = new XmlDocumentationProvider(sidecarPath, allowRedirection: true);

			Assert.That(provider.GetDocumentation("T:Acme.Billing.LicenseServer"), Is.Null);
		}
		finally
		{
			Directory.Delete(tempDir, recursive: true);
		}
	}

	[TestCase(false, TestName = "IgnoresRelativeRedirectOutsideTrustedDirectory")]
	[TestCase(true, TestName = "IgnoresAbsoluteRedirectOutsideTrustedDirectory")]
	public void IgnoresRedirectOutsideTrustedDirectory(bool useAbsolutePath)
	{
		string tempDir = Path.Combine(Path.GetTempPath(), "XmlDocRedirect_" + Guid.NewGuid().ToString("N"));
		string sourceDir = Path.Combine(tempDir, "framework");
		string victimDir = Path.Combine(tempDir, "victim");
		Directory.CreateDirectory(sourceDir);
		Directory.CreateDirectory(victimDir);
		string sidecarPath = Path.Combine(sourceDir, "Stub.xml");
		string victimPath = Path.Combine(victimDir, "Acme.Billing.xml");
		string redirect = useAbsolutePath ? victimPath : Path.Combine("..", "victim", "Acme.Billing.xml");
		File.WriteAllText(sidecarPath, $"<doc redirect=\"{redirect}\" />");
		File.WriteAllText(victimPath, """
			<doc>
				<members>
					<member name="T:Acme.Billing.LicenseServer">
						<summary>Internal documentation marker.</summary>
					</member>
				</members>
			</doc>
			""");
		try
		{
			var provider = new XmlDocumentationProvider(sidecarPath, allowRedirection: true);

			Assert.That(provider.GetDocumentation("T:Acme.Billing.LicenseServer"), Is.Null);
		}
		finally
		{
			Directory.Delete(tempDir, recursive: true);
		}
	}

	[Test]
	public void IgnoresProgramFilesPlaceholderWhenProgramFilesDirectoryIsUnavailable()
	{
		if (!string.IsNullOrEmpty(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)))
			Assert.Ignore("This placeholder resolves to the filesystem root only when Program Files is unavailable.");

		string tempDir = Path.Combine(Path.GetTempPath(), "XmlDocRedirect_" + Guid.NewGuid().ToString("N"));
		string assemblyDir = Path.Combine(tempDir, "assembly");
		string victimDir = Path.Combine(tempDir, "victim");
		Directory.CreateDirectory(assemblyDir);
		Directory.CreateDirectory(victimDir);
		string sidecarPath = Path.Combine(assemblyDir, "Evil.xml");
		string victimPath = Path.Combine(victimDir, "Acme.Billing.xml");
		string targetPath = victimPath.Substring(Path.GetPathRoot(victimPath).Length);
		string redirect = "%PROGRAMFILESDIR%" + targetPath.Replace(Path.DirectorySeparatorChar, '/');
		File.WriteAllText(sidecarPath, $"<doc redirect=\"{redirect}\" />");
		File.WriteAllText(victimPath, """
			<doc>
				<members>
					<member name="T:Acme.Billing.LicenseServer">
						<summary>Internal documentation marker.</summary>
					</member>
				</members>
			</doc>
			""");
		try
		{
			var provider = new XmlDocumentationProvider(sidecarPath, allowRedirection: true);

			Assert.That(provider.GetDocumentation("T:Acme.Billing.LicenseServer"), Is.Null);
		}
		finally
		{
			Directory.Delete(tempDir, recursive: true);
		}
	}
}
