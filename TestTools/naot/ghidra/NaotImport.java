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

import java.io.File;
import java.io.PrintWriter;
import java.nio.file.Files;
import java.util.List;

import ghidra.app.decompiler.DecompInterface;
import ghidra.app.decompiler.DecompileResults;
import ghidra.app.script.GhidraScript;
import ghidra.program.model.address.Address;
import ghidra.program.model.listing.Function;
import ghidra.program.model.mem.Memory;
import ghidra.program.model.mem.MemoryBlock;
import ghidra.program.model.symbol.SourceType;
import ghidra.program.model.symbol.SymbolUtilities;

/**
 * Feeds the output of "naot dump" into Ghidra.
 *
 * As a pre-script ("labels <dump dir>") it fills the rehydrated data section, which is empty in
 * the file, and labels every address the dump knows. As a post-script
 * ("decompile <name filter> <output file>") it writes the decompiler output of matching functions.
 */
public class NaotImport extends GhidraScript {

	@Override
	public void run() throws Exception {
		String[] args = getScriptArgs();
		if (args.length >= 2 && args[0].equals("labels")) {
			labels(new File(args[1]));
		}
		else if (args.length >= 3 && args[0].equals("decompile")) {
			decompile(args[1], new File(args[2]));
		}
		else {
			throw new IllegalArgumentException("usage: labels <dump dir> | decompile <filter> <output file>");
		}
	}

	private Address at(long rva) {
		return currentProgram.getImageBase().add(rva);
	}

	private void labels(File dir) throws Exception {
		File hydrated = new File(dir, "hydrated.bin");
		if (hydrated.exists()) {
			long rva = Long.decode(Files.readString(new File(dir, "hydrated.rva").toPath()).trim());
			Memory memory = currentProgram.getMemory();
			MemoryBlock block = memory.getBlock(at(rva));
			if (block != null && !block.isInitialized()) {
				memory.convertToInitialized(block, (byte) 0);
			}
			memory.setBytes(at(rva), Files.readAllBytes(hydrated.toPath()));
		}
		int functions = 0, data = 0;
		List<String> lines = Files.readAllLines(new File(dir, "labels.tsv").toPath());
		for (String line : lines) {
			String[] parts = line.split("\t", 3);
			if (parts.length < 3) {
				continue;
			}
			Address address = at(Long.decode(parts[0]));
			String name = SymbolUtilities.replaceInvalidChars(parts[2], true);
			if (name.length() > 500) {
				name = name.substring(0, 500);
			}
			if (parts[1].equals("function")) {
				disassemble(address);
				Function function = getFunctionAt(address);
				if (function == null) {
					function = createFunction(address, name);
				}
				if (function != null) {
					function.setName(name, SourceType.IMPORTED);
					functions++;
					continue;
				}
			}
			createLabel(address, name, true, SourceType.IMPORTED);
			data++;
		}
		println("naot: labeled " + functions + " functions and " + data + " data addresses");
	}

	private void decompile(String filter, File output) throws Exception {
		DecompInterface decompiler = new DecompInterface();
		decompiler.openProgram(currentProgram);
		int count = 0;
		try (PrintWriter writer = new PrintWriter(output, "UTF-8")) {
			for (Function function : currentProgram.getFunctionManager().getFunctions(true)) {
				if (!function.getName().contains(filter)) {
					continue;
				}
				DecompileResults results = decompiler.decompileFunction(function, 120, monitor);
				writer.println("// " + function.getName() + " at " + function.getEntryPoint());
				writer.println(results.decompileCompleted() ? results.getDecompiledFunction().getC() : "// failed: " + results.getErrorMessage());
				count++;
			}
		}
		decompiler.dispose();
		println("naot: decompiled " + count + " functions to " + output);
	}
}
