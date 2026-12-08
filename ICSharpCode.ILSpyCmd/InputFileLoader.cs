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
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;

using ICSharpCode.Decompiler;
using ICSharpCode.Decompiler.Metadata;
using ICSharpCode.ILSpyX;
using ICSharpCode.ILSpyX.FileLoaders;

namespace ICSharpCode.ILSpyCmd
{
	/// <summary>
	/// Thrown when the input file is a package (a single-file bundle, an archive) and the entry
	/// to work on was either not named or names nothing in the package. The message is the
	/// complete text to print, including the entries to choose from.
	/// </summary>
	public sealed class PackageEntryRequiredException : Exception
	{
		public PackageEntryRequiredException(string message, int exitCode)
			: base(message)
		{
			this.ExitCode = exitCode;
		}

		public int ExitCode { get; }
	}

	/// <summary>
	/// Turns an input file name into the module to work on. Every mode of the tool loads its
	/// input through here, so a package is recognized the same way in all of them.
	/// </summary>
	static class InputFileLoader
	{
		static readonly FileLoaderRegistry loaders = new FileLoaderRegistry();

		/// <summary>
		/// Loads <paramref name="fileName"/>, or the entry named by <paramref name="entryName"/>
		/// if the file turns out to be a package.
		/// </summary>
		/// <exception cref="PackageEntryRequiredException">
		/// The file is a package and <paramref name="entryName"/> is null or unknown.
		/// </exception>
		public static PEFile Load(string fileName, string entryName, bool applyWinRTProjections = true)
		{
			var file = LoadMetadata(fileName, entryName, applyWinRTProjections);
			if (file is PEFile module)
			{
				return module;
			}
			file.Dispose();
			throw new BadImageFormatException($"'{fileName}' contains metadata, but no PE image.");
		}

		/// <summary>
		/// Like <see cref="Load"/>, but also accepts a file that carries metadata without a PE
		/// image around it: a standalone Portable PDB, or a raw metadata blob.
		/// </summary>
		public static MetadataFile LoadMetadata(string fileName, string entryName, bool applyWinRTProjections = true)
		{
			var context = new FileLoadContext(applyWinRTProjections, null);
			var result = LoadFile(fileName, context);
			if (result?.Package is { } package)
			{
				return LoadPackageEntry(package, fileName, entryName, context);
			}
			if (result?.MetadataFile is { } file)
			{
				return file;
			}
			// Not a file any loader recognized: let PEFile report what is wrong with it, which is
			// the error the tool has always produced for such input.
			return new PEFile(fileName, metadataOptions: MetadataOptions(context));
		}

		/// <summary>
		/// Loads the selected package entry when <paramref name="fileName"/> is a package, and
		/// returns false for ordinary files so callers can keep path-based behavior.
		/// </summary>
		public static bool TryLoadPackageEntry(string fileName, string entryName, bool applyWinRTProjections, out PEFile module)
		{
			var context = new FileLoadContext(applyWinRTProjections, null);
			var result = LoadFile(fileName, context);
			if (result?.Package is { } package)
			{
				module = LoadPackageEntry(package, fileName, entryName, context);
				return true;
			}
			module = null;
			return false;
		}

		static LoadResult LoadFile(string fileName, FileLoadContext context)
		{
			using var stream = new FileStream(fileName, FileMode.Open, FileAccess.Read);
			foreach (var loader in loaders.RegisteredLoaders)
			{
				stream.Position = 0;
				LoadResult result;
				try
				{
					// Blocking is fine for the input file: it is loaded before any work is queued
					// to the thread pool, so a loader that reads asynchronously gets its thread.
					result = loader.Load(fileName, stream, context).GetAwaiter().GetResult();
				}
				catch (Exception)
				{
					// A loader that chokes on a file it does not own says nothing about the file.
					// If no other loader claims it either, the caller reloads it as a PE file and
					// reports the failure from there.
					continue;
				}
				if (result?.IsSuccess == true)
					return result;
			}
			return null;
		}

		static PEFile LoadPackageEntry(LoadedPackage package, string packageFileName, string entryName, FileLoadContext context)
		{
			var managedEntries = GetManagedEntries(package);
			string kind = package.Kind == LoadedPackage.PackageKind.Bundle ? "single-file bundle" : "package";

			if (string.IsNullOrEmpty(entryName))
			{
				throw new PackageEntryRequiredException(
					BuildListing($"error: {kind}; name an entry with --bundle-entry <name>.", package, managedEntries),
					ProgramExitCodes.EX_USAGE);
			}

			var entry = managedEntries.FirstOrDefault(e => string.Equals(entryName, e.Name, StringComparison.OrdinalIgnoreCase));
			if (entry == null)
			{
				throw new PackageEntryRequiredException(
					BuildListing($"error: '{entryName}' is not a managed entry of this {kind}.", package, managedEntries),
					ProgramExitCodes.EX_DATAERR);
			}

			using var stream = entry.TryOpenStream();
			if (stream == null)
			{
				throw new PackageEntryRequiredException(
					$"error: entry '{entry.Name}' could not be read from the {kind}.",
					ProgramExitCodes.EX_DATAERR);
			}
			stream.Position = 0;
			return new PEFile(LoadedPackage.GetEntryFileName(packageFileName, entry.Name), stream,
				PEStreamOptions.PrefetchEntireImage | PEStreamOptions.LeaveOpen,
				MetadataOptions(context));
		}

		/// <summary>
		/// The entries worth decompiling. A bundle manifest states the type of each entry; an
		/// archive - and a bundle whose entries are all typed as unknown - is filtered by
		/// extension instead.
		/// </summary>
		static IReadOnlyList<PackageEntry> GetManagedEntries(LoadedPackage package)
		{
			var assemblyNames = GetAssemblyEntryNames(package);
			if (assemblyNames.Count > 0)
			{
				return package.Entries.Where(e => assemblyNames.Contains(e.Name)).ToList();
			}
			return package.Entries
				.Where(e => e.Name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
					|| e.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
				.ToList();
		}

		static HashSet<string> GetAssemblyEntryNames(LoadedPackage package)
		{
			var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			var entries = package.BundleHeader.Entries;
			if (!entries.IsDefaultOrEmpty)
			{
				foreach (var entry in entries)
				{
					if (entry.Type == SingleFileBundle.FileType.Assembly)
						names.Add(entry.RelativePath);
				}
			}
			return names;
		}

		/// <summary>
		/// The name of the application assembly, or null if it cannot be determined. The manifest
		/// carries no entry-point marker, so it is derived the way the host does it: from the
		/// runtime-config entry, whose name is the application name plus ".runtimeconfig.json".
		/// </summary>
		static string FindEntryPoint(LoadedPackage package, IReadOnlyList<PackageEntry> managedEntries)
		{
			const string suffix = ".runtimeconfig.json";
			var entries = package.BundleHeader.Entries;
			if (entries.IsDefaultOrEmpty)
				return null;
			foreach (var entry in entries)
			{
				if (entry.Type != SingleFileBundle.FileType.RuntimeConfigJson)
					continue;
				if (!entry.RelativePath.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
					continue;
				string candidate = entry.RelativePath[..^suffix.Length] + ".dll";
				var match = managedEntries.FirstOrDefault(e => string.Equals(candidate, e.Name, StringComparison.OrdinalIgnoreCase));
				if (match != null)
					return match.Name;
			}
			return null;
		}

		static string BuildListing(string message, LoadedPackage package, IReadOnlyList<PackageEntry> managedEntries)
		{
			var text = new StringBuilder(message);
			if (managedEntries.Count == 0)
			{
				text.Append(" It contains no managed entries.");
				return text.ToString();
			}
			string entryPoint = FindEntryPoint(package, managedEntries);
			text.AppendLine(" Managed entries:");
			foreach (var entry in managedEntries)
			{
				text.Append("  ").Append(entry.Name);
				if (entry.Name == entryPoint)
					text.Append("  (entry point)");
				text.AppendLine();
			}
			return text.ToString().TrimEnd();
		}

		static MetadataReaderOptions MetadataOptions(FileLoadContext context)
		{
			return context.ApplyWinRTProjections
				? MetadataReaderOptions.ApplyWindowsRuntimeProjections
				: MetadataReaderOptions.None;
		}
	}

	/// <summary>
	/// Resolves references in the folder of a Xamarin app as well as in an ordinary one. A
	/// referenced file is loaded as a PE image, as the base resolver does; a file that is not one
	/// gets a second chance as a Xamarin compressed module, which is how such an app ships every
	/// assembly. Anything else found under a reference's name leaves the reference unresolved.
	/// </summary>
	sealed class FileLoaderAssemblyResolver : UniversalAssemblyResolver
	{
		static readonly XamarinCompressedFileLoader compressedLoader = new XamarinCompressedFileLoader();
		static readonly object decompressionLock = new object();

		readonly FileLoadContext context;

		// Every type system built on this resolver asks for the same references again, and each
		// answer would decompress the file anew. A file that failed to load is remembered too.
		readonly ConcurrentDictionary<string, Lazy<PEFile>> compressedModules = new ConcurrentDictionary<string, Lazy<PEFile>>();

		public FileLoaderAssemblyResolver(string mainAssemblyFileName, string targetFramework, bool applyWinRTProjections)
			: base(mainAssemblyFileName, throwOnError: false, targetFramework,
				metadataOptions: applyWinRTProjections ? MetadataReaderOptions.ApplyWindowsRuntimeProjections : MetadataReaderOptions.None)
		{
			context = new FileLoadContext(applyWinRTProjections, null);
		}

		protected override MetadataFile LoadModuleFromFile(string fileName)
		{
			try
			{
				// The plain load comes first because it maps the file and reads on demand, which
				// is what keeps the many framework references of an ordinary run cheap.
				return base.LoadModuleFromFile(fileName);
			}
			catch (BadImageFormatException)
			{
				var module = compressedModules.GetOrAdd(fileName, f => new Lazy<PEFile>(() => LoadCompressed(f))).Value;
				if (module == null)
					throw;
				return module;
			}
		}

		PEFile LoadCompressed(string fileName)
		{
			try
			{
				// The loader reads its stream asynchronously. From memory that completes at once;
				// from a file it needs another thread-pool thread, and the pool is busy with the
				// resolve requests that are blocked here waiting for exactly that.
				using var stream = new MemoryStream(File.ReadAllBytes(fileName));
				// One file at a time: decompressing holds buffers of the size the file claims to
				// have, and the references of a module are resolved in parallel.
				lock (decompressionLock)
				{
					var result = compressedLoader.Load(fileName, stream, context).GetAwaiter().GetResult();
					return result?.MetadataFile as PEFile;
				}
			}
			catch (Exception ex) when (ex is InvalidDataException or BadImageFormatException or MetadataFileNotSupportedException
				or IOException or UnauthorizedAccessException)
			{
				return null;
			}
		}
	}
}
