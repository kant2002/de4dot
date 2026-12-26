/*
    Copyright (C) 2011-2015 de4dot@gmail.com

    This file is part of de4dot.

    de4dot is free software: you can redistribute it and/or modify
    it under the terms of the GNU General Public License as published by
    the Free Software Foundation, either version 3 of the License, or
    (at your option) any later version.

    de4dot is distributed in the hope that it will be useful,
    but WITHOUT ANY WARRANTY; without even the implied warranty of
    MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
    GNU General Public License for more details.

    You should have received a copy of the GNU General Public License
    along with de4dot.  If not, see <http://www.gnu.org/licenses/>.
*/

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using dnlib.DotNet.Writer;
using dnlib.PE;
using AssemblyData;
using de4dot.code.deobfuscators;
using de4dot.blocks;
using de4dot.blocks.cflow;
using de4dot.code.AssemblyClient;
using de4dot.code.renamer;

namespace de4dot.code {
	public class ObfuscatedFile : IObfuscatedFile, IDeobfuscatedFile {
		Options options;
		ModuleDefMD module;
		IDeobfuscator deob;
		IDeobfuscatorContext deobfuscatorContext;
		AssemblyModule assemblyModule;
		IAssemblyClient assemblyClient;
		DynamicStringInliner dynamicStringInliner;
		IAssemblyClientFactory assemblyClientFactory;
		SavedMethodBodies savedMethodBodies;
		bool userStringDecrypterMethods = false;

		class SavedMethodBodies {
			Dictionary<MethodDef, SavedMethodBody> savedMethodBodies = new Dictionary<MethodDef, SavedMethodBody>();

			class SavedMethodBody {
				MethodDef method;
				IList<Instruction> instructions;
				IList<ExceptionHandler> exceptionHandlers;

				public SavedMethodBody(MethodDef method) {
					this.method = method;
					DotNetUtils.CopyBody(method, out instructions, out exceptionHandlers);
				}

				public void Restore() => DotNetUtils.RestoreBody(method, instructions, exceptionHandlers);
			}

			public void Save(MethodDef method) {
				if (IsSaved(method))
					return;
				savedMethodBodies[method] = new SavedMethodBody(method);
			}

			public void RestoreAll() {
				foreach (var smb in savedMethodBodies.Values)
					smb.Restore();
				savedMethodBodies.Clear();
			}

			public bool IsSaved(MethodDef method) => savedMethodBodies.ContainsKey(method);
		}

		public class Options {
			public string Filename { get; set; }
			public string NewFilename { get; set; }
			public string ForcedObfuscatorType { get; set; }
			public DecrypterType StringDecrypterType { get; set; }
			public List<string> StringDecrypterMethods { get; private set; }
			public bool ControlFlowDeobfuscation { get; set; }
			public bool KeepObfuscatorTypes { get; set; }
			public bool PreserveTokens { get; set; }
			public MetadataFlags MetadataFlags { get; set; }
			public RenamerFlags RenamerFlags { get; set; }

			public Options() {
				StringDecrypterType = DecrypterType.Default;
				StringDecrypterMethods = new List<string>();
			}
		}

		public string Filename => options.Filename;
		public string NewFilename => options.NewFilename;
		public ModuleDefMD ModuleDefMD => module;
		public INameChecker NameChecker => deob;
		public bool RenameResourcesInCode => deob.TheOptions.RenameResourcesInCode;
		public bool RemoveNamespaceWithOneType => (deob.RenamingOptions & RenamingOptions.RemoveNamespaceIfOneType) != 0;
		public bool RenameResourceKeys => (deob.RenamingOptions & RenamingOptions.RenameResourceKeys) != 0;
		public IDeobfuscator Deobfuscator => deob;
		public IDeobfuscatorContext DeobfuscatorContext {
			get => deobfuscatorContext;
			set => deobfuscatorContext = value;
		}

		public ObfuscatedFile(Options options, ModuleContext moduleContext, IAssemblyClientFactory assemblyClientFactory) {
			this.assemblyClientFactory = assemblyClientFactory;
			this.options = options;
			userStringDecrypterMethods = options.StringDecrypterMethods.Count > 0;
			options.Filename = Utils.GetFullPath(options.Filename);
			assemblyModule = new AssemblyModule(options.Filename, moduleContext);

			if (options.NewFilename == null)
				options.NewFilename = GetDefaultNewFilename();

			if (string.Equals(options.Filename, options.NewFilename, StringComparison.OrdinalIgnoreCase))
				throw new UserException($"filename is same as new filename! ({options.Filename})");
		}

		string GetDefaultNewFilename() {
			string newFilename = Path.GetFileNameWithoutExtension(options.Filename) + "-cleaned" + Path.GetExtension(options.Filename);
			return Path.Combine(Path.GetDirectoryName(options.Filename), newFilename);
		}

		public void Load(IList<IDeobfuscator> deobfuscators) {
			try {
				LoadModule(deobfuscators);
				TheAssemblyResolver.Instance.AddSearchDirectory(Utils.GetDirName(Filename));
				TheAssemblyResolver.Instance.AddSearchDirectory(Utils.GetDirName(NewFilename));
				DetectObfuscator(deobfuscators);
				if (deob == null)
					throw new ApplicationException("Could not detect obfuscator!");
				InitializeDeobfuscator();
			}
			finally {
				foreach (var d in deobfuscators) {
					if (d != deob && d != null)
						d.Dispose();
				}
			}
		}

		void LoadModule(IEnumerable<IDeobfuscator> deobfuscators) {
			var oldModule = module;
			try {
				module = assemblyModule.Load();
			}
			catch (BadImageFormatException) {
				if (!UnpackNativeImage(deobfuscators))
					throw new BadImageFormatException();
				Logger.v("Unpacked native file");
			}
			finally {
				if (oldModule != null)
					oldModule.Dispose();
			}
		}

		bool UnpackNativeImage(IEnumerable<IDeobfuscator> deobfuscators) {
			using (var peImage = new PEImage(Filename)) {
				foreach (var deob in deobfuscators) {
					byte[] unpackedData = null;
					try {
						unpackedData = deob.UnpackNativeFile(peImage);
					}
					catch {
					}
					if (unpackedData == null)
						continue;

					var oldModule = module;
					try {
						module = assemblyModule.Load(unpackedData);
					}
					catch {
						Logger.w("Could not load unpacked data. File: {0}, deobfuscator: {0}", peImage.Filename ?? "(unknown filename)", deob.TypeLong);
						continue;
					}
					finally {
						if (oldModule != null)
							oldModule.Dispose();
					}
					this.deob = deob;
					return true;
				}
			}

			return false;
		}

		void InitializeDeobfuscator() {
			if (options.StringDecrypterType == DecrypterType.Default)
				options.StringDecrypterType = deob.DefaultDecrypterType;
			if (options.StringDecrypterType == DecrypterType.Default)
				options.StringDecrypterType = DecrypterType.Static;

			deob.Operations = CreateOperations();
		}

		IOperations CreateOperations() {
			var op = new Operations();

			switch (options.StringDecrypterType) {
			case DecrypterType.None:
				op.DecryptStrings = OpDecryptString.None;
				break;
			case DecrypterType.Static:
				op.DecryptStrings = OpDecryptString.Static;
				break;
			default:
				op.DecryptStrings = OpDecryptString.Dynamic;
				break;
			}

			op.KeepObfuscatorTypes = options.KeepObfuscatorTypes;
			op.MetadataFlags = options.MetadataFlags;
			op.RenamerFlags = options.RenamerFlags;

			return op;
		}

		void DetectObfuscator(IEnumerable<IDeobfuscator> deobfuscators) {

			// The deobfuscators may call methods to deobfuscate control flow and decrypt
			// strings (statically) in order to detect the obfuscator.
			if (!options.ControlFlowDeobfuscation || options.StringDecrypterType == DecrypterType.None)
				savedMethodBodies = new SavedMethodBodies();

			// It's not null if it unpacked a native file
			if (deob != null) {
				deob.Initialize(module);
				deob.DeobfuscatedFile = this;
				deob.Detect();
				return;
			}

			foreach (var deob in deobfuscators) {
				deob.Initialize(module);
				deob.DeobfuscatedFile = this;
			}

			if (options.ForcedObfuscatorType != null) {
				foreach (var deob in deobfuscators) {
					if (string.Equals(options.ForcedObfuscatorType, deob.Type, StringComparison.OrdinalIgnoreCase)) {
						this.deob = deob;
						deob.Detect();
						return;
					}
				}
			}
			else
				deob = DetectObfuscator2(deobfuscators);
		}

		IDeobfuscator DetectObfuscator2(IEnumerable<IDeobfuscator> deobfuscators) {
			var allDetected = new List<IDeobfuscator>();
			IDeobfuscator detected = null;
			int detectVal = 0;
			foreach (var deob in deobfuscators) {
				this.deob = deob;	// So we can call deob.CanInlineMethods in deobfuscate()
				int val;
				try {
					val = deob.Detect();
				}
				catch {
					val = deob.Type == "un" ? 1 : 0;
				}
				Logger.v("{0,3}: {1}", val, deob.TypeLong);
				if (val > 0 && deob.Type != "un")
					allDetected.Add(deob);
				if (val > detectVal) {
					detectVal = val;
					detected = deob;
				}
			}
			deob = null;

			if (allDetected.Count > 1) {
				Logger.n("More than one obfuscator detected:");
				Logger.Instance.Indent();
				foreach (var deob in allDetected)
					Logger.n("{0} (use: -p {1})", deob.Name, deob.Type);
				Logger.Instance.DeIndent();
			}

			return detected;
		}

		MetadataFlags GetMetadataFlags() {
			var mdFlags = options.MetadataFlags | deob.MetadataFlags;

			// Always preserve tokens if it's an unknown obfuscator
			if (deob.Type == "un") {
				mdFlags |= MetadataFlags.PreserveRids |
						MetadataFlags.PreserveUSOffsets |
						MetadataFlags.PreserveBlobOffsets |
						MetadataFlags.PreserveExtraSignatureData;
			}

			return mdFlags;
		}

		public void Save() {
			Logger.n("Saving module {0}", options.NewFilename);
			var mdFlags = GetMetadataFlags();
			if (!options.ControlFlowDeobfuscation)
				mdFlags |= MetadataFlags.KeepOldMaxStack;
			assemblyModule.Save(options.NewFilename, mdFlags, new PrintNewTokens(module, deob as IModuleWriterListener));
		}

		public void Save(Stream destinationStream) {
			Logger.n($"Saving module to stream");
			var mdFlags = GetMetadataFlags();
			if (!options.ControlFlowDeobfuscation)
				mdFlags |= MetadataFlags.KeepOldMaxStack;
			assemblyModule.Save(destinationStream, mdFlags, new PrintNewTokens(module, deob as IModuleWriterListener));
		}

		IList<MethodDef> GetAllMethods() {
			var list = new List<MethodDef>();

			foreach (var type in module.GetTypes()) {
				foreach (var method in type.Methods)
					list.Add(method);
			}

			return list;
		}

		/// <summary>
		///     Full name to definition, for the proxy methods worth inlining: static methods whose
		///     whole body is <c>ldarg.0 .. ldarg.N; call/callvirt/newobj target; ret</c>, forwarding
		///     their arguments unchanged. Each call site is rewritten to invoke the target directly.
		/// </summary>
		private Dictionary<string, MethodDef> inlineCandidate;
		public void DeobfuscateBegin() {
			inlineCandidate = new();
			foreach (var m in GetAllMethods().Where(_ => _.HasBody && _.Body.HasInstructions)) {
				if (m.IsStatic && m.Parameters.Count + 2 == m.Body.Instructions.Count) {
					var callInstruction = m.Body.Instructions[m.Parameters.Count];
					if (callInstruction.OpCode == OpCodes.Call || callInstruction.OpCode == OpCodes.Callvirt || callInstruction.OpCode == OpCodes.Newobj) {
						bool isValidInlineTarget = true;
						for (int i = 0; i < m.Parameters.Count; i++) {
							var ldarg = m.Body.Instructions[i];
							if ((i == 0 && ldarg.OpCode != OpCodes.Ldarg_0)) {
								isValidInlineTarget = false;
								break;
							}
							if ((i == 1 && ldarg.OpCode != OpCodes.Ldarg_1)) {
								isValidInlineTarget = false;
								break;
							}
							if ((i == 2 && ldarg.OpCode != OpCodes.Ldarg_2)) {
								isValidInlineTarget = false;
								break;
							}
							if ((i == 3 && ldarg.OpCode != OpCodes.Ldarg_3)) {
								isValidInlineTarget = false;
								break;
							}
							if (i > 3 && !((ldarg.OpCode == OpCodes.Ldarg && i == (int)ldarg.Operand) || (ldarg.OpCode == OpCodes.Ldarg_S && i == ((dnlib.DotNet.Parameter)ldarg.Operand).Index))) {
								isValidInlineTarget = false;
								break;
							}
						}

						if (isValidInlineTarget) {
							inlineCandidate.Add(m.FullName, m);
						}
					}					
				}
			}
			switch (options.StringDecrypterType) {
			case DecrypterType.None:
				CheckSupportedStringDecrypter(StringFeatures.AllowNoDecryption);
				break;

			case DecrypterType.Static:
				CheckSupportedStringDecrypter(StringFeatures.AllowStaticDecryption);
				break;

			case DecrypterType.Delegate:
			case DecrypterType.Emulate:
				CheckSupportedStringDecrypter(StringFeatures.AllowDynamicDecryption);
				var newProcFactory = assemblyClientFactory as NewProcessAssemblyClientFactory;
				if (newProcFactory != null)
					assemblyClient = newProcFactory.Create(AssemblyServiceType.StringDecrypter, module);
				else
					assemblyClient = assemblyClientFactory.Create(AssemblyServiceType.StringDecrypter);
				assemblyClient.Connect();
				break;

			default:
				throw new ApplicationException($"Invalid string decrypter type '{options.StringDecrypterType}'");
			}
		}

		public void CheckSupportedStringDecrypter(StringFeatures feature) {
			if ((deob.StringFeatures & feature) == feature)
				return;
			throw new UserException($"Deobfuscator {deob.TypeLong} does not support this string decryption type");
		}

		public void Deobfuscate() {
			Logger.n("Cleaning {0}", options.Filename);
			InitAssemblyClient();

			for (int i = 0; ; i++) {
				byte[] fileData = null;
				DumpedMethods dumpedMethods = null;
				if (!deob.GetDecryptedModule(i, ref fileData, ref dumpedMethods))
					break;
				ReloadModule(fileData, dumpedMethods);
			}

			deob.DeobfuscateBegin();
			DeobfuscateMethods();
			deob.DeobfuscateEnd();
		}

		void ReloadModule(byte[] newModuleData, DumpedMethods dumpedMethods) {
			Logger.v("Reloading decrypted assembly (original filename: {0})", Filename);
			simpleDeobfuscatorFlags.Clear();
			using (var oldModule = module) {
				module = assemblyModule.Reload(newModuleData, CreateDumpedMethodsRestorer(dumpedMethods), deob as IStringDecrypter);
				deob = deob.ModuleReloaded(module);
			}
			InitializeDeobfuscator();
			deob.DeobfuscatedFile = this;
			UpdateDynamicStringInliner();
		}

		DumpedMethodsRestorer CreateDumpedMethodsRestorer(DumpedMethods dumpedMethods) {
			if (dumpedMethods == null || dumpedMethods.Count == 0)
				return null;
			return new DumpedMethodsRestorer(dumpedMethods);
		}

		void InitAssemblyClient() {
			if (assemblyClient == null)
				return;

			assemblyClient.WaitConnected();
			assemblyClient.StringDecrypterService.LoadAssembly(options.Filename);

			if (options.StringDecrypterType == DecrypterType.Delegate)
				assemblyClient.StringDecrypterService.SetStringDecrypterType(AssemblyData.StringDecrypterType.Delegate);
			else if (options.StringDecrypterType == DecrypterType.Emulate)
				assemblyClient.StringDecrypterService.SetStringDecrypterType(AssemblyData.StringDecrypterType.Emulate);
			else
				throw new ApplicationException($"Invalid string decrypter type '{options.StringDecrypterType}'");

			dynamicStringInliner = new DynamicStringInliner(assemblyClient);
			UpdateDynamicStringInliner();
		}

		void UpdateDynamicStringInliner() {
			if (dynamicStringInliner != null)
				dynamicStringInliner.Initialize(GetMethodInfos());
		}

		IEnumerable<StringDecrypterMethodInfo> GetMethodInfos() {
			if (!userStringDecrypterMethods) {
				// A deobfuscator that does not provide the richer form is not broken, just older --
				// wrap its tokens. See IStringDecrypterMethodInfoProvider for why this is a test
				// rather than a member on IDeobfuscator.
				if (deob is IStringDecrypterMethodInfoProvider provider)
					return provider.GetStringDecrypterMethodInfos();
				return deob.GetStringDecrypterMethods().Select(token => new StringDecrypterMethodInfo(token));
			}

			var infos = new List<StringDecrypterMethodInfo>();

			foreach (var val in options.StringDecrypterMethods) {
				var tokenStr = val.Trim();
				if (Utils.StartsWith(tokenStr, "0x", StringComparison.OrdinalIgnoreCase))
					tokenStr = tokenStr.Substring(2);
				if (int.TryParse(tokenStr, NumberStyles.HexNumber, null, out int methodToken))
					infos.Add(new StringDecrypterMethodInfo(methodToken));
				else
					infos.AddRange(FindMethodInfos(val));
			}

			return infos;
		}

		IEnumerable<StringDecrypterMethodInfo> FindMethodInfos(string methodDesc) {
			var infos = new List<StringDecrypterMethodInfo>();

			SplitMethodDesc(methodDesc, out string typeString, out string methodName, out var argsStrings);

			foreach (var type in module.GetTypes()) {
				if (typeString != null && typeString != type.FullName)
					continue;
				foreach (var method in type.Methods) {
					if (!method.IsStatic)
						continue;
					// A MethodSig can carry a null RetType when the signature blob was truncated or
					// nested past dnlib's recursion limit, which is a thing obfuscators emit
					// deliberately. Reading .ElementType off it turns that into an NRE that aborts
					// the whole scan, so null-check both the sig and the return type first.
					var ret = method.MethodSig?.GetRetType();
					if (ret == null || (ret.ElementType != ElementType.String && ret.ElementType != ElementType.Object))
						continue;
					if (methodName != null && methodName != method.Name)
						continue;

					var sig = method.MethodSig;
					if (argsStrings == null) {
						if (sig.Params.Count == 0)
							continue;
					}
					else {
						if (argsStrings.Length != sig.Params.Count)
							continue;
						for (int i = 0; i < argsStrings.Length; i++) {
							if (argsStrings[i] != sig.Params[i].FullName)
								continue;
						}
					}

					Logger.v("Adding string decrypter; token: {0:X8}, method: {1}", method.MDToken.ToInt32(), Utils.RemoveNewlines(method.FullName));
					infos.Add(new StringDecrypterMethodInfo(method.MDToken.ToInt32()));
				}
			}

			return infos;
		}

		static void SplitMethodDesc(string methodDesc, out string type, out string name, out string[] args) {
			string stringArgs = null;
			args = null;
			type = null;
			name = null;

			var remaining = methodDesc;
			int index = remaining.LastIndexOf("::");
			if (index >= 0) {
				type = remaining.Substring(0, index);
				remaining = remaining.Substring(index + 2);
			}

			index = remaining.IndexOf('(');
			if (index >= 0) {
				name = remaining.Substring(0, index);
				remaining = remaining.Substring(index);
			}
			else {
				name = remaining;
				remaining = "";
			}

			if (Utils.StartsWith(remaining, "(", StringComparison.Ordinal)) {
				stringArgs = remaining;
			}
			else if (remaining.Length > 0)
				throw new UserException($"Invalid method desc: '{methodDesc}'");

			if (stringArgs != null) {
				if (Utils.StartsWith(stringArgs, "(", StringComparison.Ordinal))
					stringArgs = stringArgs.Substring(1);
				if (stringArgs.EndsWith(")", StringComparison.Ordinal))
					stringArgs = stringArgs.Substring(0, stringArgs.Length - 1);
				args = stringArgs.Split(',');
				for (int i = 0; i < args.Length; i++)
					args[i] = args[i].Trim();
			}

			if (type == "")
				type = null;
			if (name == "")
				name = null;
		}

		public void DeobfuscateEnd() {
			// Remove a candidate only if it is still attached and no remaining body references it
			// (calls that were not inlined, ldftn for delegates, etc.).
			var stillReferenced = new HashSet<MethodDef>();
			foreach (var method in GetAllMethods()) {
				if (!method.HasBody || !method.Body.HasInstructions)
					continue;
				foreach (var instr in method.Body.Instructions) {
					if (instr.Operand is IMethod im && im.ResolveMethodDef() is MethodDef md)
						stillReferenced.Add(md);
				}
			}
			foreach (var m in inlineCandidate) {
				if (m.Value.DeclaringType is null || stillReferenced.Contains(m.Value))
					continue;
				m.Value.DeclaringType.Remove(m.Value);
			}

			DeobfuscateCleanUp();
		}

		public void DeobfuscateCleanUp() {
			if (assemblyClient != null) {
				assemblyClient.Dispose();
				assemblyClient = null;
			}
		}

		void DeobfuscateMethods() {
			if (savedMethodBodies != null) {
				savedMethodBodies.RestoreAll();
				savedMethodBodies = null;
			}
			deob.DeobfuscatedFile = null;

			if (!options.ControlFlowDeobfuscation) {
				if (options.KeepObfuscatorTypes || deob.Type == "un")
					return;
			}

			bool isVerbose = !Logger.Instance.IgnoresEvent(LoggerEvent.Verbose);
			bool isVV = !Logger.Instance.IgnoresEvent(LoggerEvent.VeryVerbose);
			if (isVerbose)
				Logger.v("Deobfuscating methods");
			var methodPrinter = new MethodPrinter();
			var cflowDeobfuscator = new BlocksCflowDeobfuscator(deob.BlocksDeobfuscators);
			foreach (var method in GetAllMethods()) {
				if (isVerbose) {
					Logger.v("Deobfuscating {0} ({1:X8})", Utils.RemoveNewlines(method), method.MDToken.ToUInt32());
					Logger.Instance.Indent();
				}

				int oldIndentLevel = Logger.Instance.IndentLevel;
				try {
					Deobfuscate(method, cflowDeobfuscator, methodPrinter, isVerbose, isVV);
				}
				catch (Exception ex) {
					if (!CanLoadMethodBody(method)) {
						if (isVerbose)
							Logger.v("Invalid method body. {0:X8}", method.MDToken.ToInt32());
						method.Body = new CilBody();
					}
					else {
						Logger.w("Could not deobfuscate method {0:X8}. Hello, E.T.: {1}",	// E.T. = exception type
								method.MDToken.ToInt32(),
								ex.GetType());
					}
				}
				finally {
					Logger.Instance.IndentLevel = oldIndentLevel;
				}
				RemoveNoInliningAttribute(method);

				if (isVerbose)
					Logger.Instance.DeIndent();
			}

			// Normal verbosity, not verbose: this is how many methods were deliberately left
			// unresolved, and a number nobody can see is a number nobody can audit against the
			// state-machine trace it is supposed to explain.
			if (numRejectedDispatchResolutions > 0)
				Logger.n("Dispatch selection: kept the unresolved form of {0} method(s) whose resolved "
					+ "state machine never terminates", numRejectedDispatchResolutions);
		}

		static bool CanLoadMethodBody(MethodDef method) {
			try {
				var body = method.Body;
				return true;
			}
			catch {
				return false;
			}
		}

		bool CanOptimizeLocals() {
			// Don't remove any locals if we must preserve StandAloneSig table
			return (GetMetadataFlags() & MetadataFlags.PreserveStandAloneSigRids) == 0;
		}

		void Deobfuscate(MethodDef method, BlocksCflowDeobfuscator cflowDeobfuscator, MethodPrinter methodPrinter, bool isVerbose, bool isVV) {
			if (!HasNonEmptyBody(method))
				return;

			// Inline proxy methods: replace `call <proxy>` with the proxy's own target instruction.
			// Both the opcode and the operand have to be copied. A proxy may forward through newobj
			// or callvirt, and keeping `call` while swapping only the operand leaves the call site
			// with the wrong stack behaviour -- newobj pushes where call may not, so the body no
			// longer balances and readers of the result fail on it.
			var rewritten = false;
			for (var i = 0; i < method.Body.Instructions.Count; i++) {
				var instr = method.Body.Instructions[i];
				if (instr.OpCode == OpCodes.Call) {
					var targetMethod = (IMethod?)instr.Operand;
					if (targetMethod is null) continue;
					if (inlineCandidate.TryGetValue(targetMethod.ResolveMethodDef()?.FullName ?? targetMethod.FullName, out var methodToInline)) {
						var targetInstr = methodToInline.Body.Instructions[methodToInline.Parameters.Count];
						instr.OpCode = targetInstr.OpCode;
						instr.Operand = targetInstr.Operand;
						rewritten = true;
					}
				}
			}

			if (rewritten) {	
				method.Body.KeepOldMaxStack = true;
			}

			var blocks = new Blocks(method);

			int numRemovedLocals = 0;
			int oldNumInstructions = method.Body.Instructions.Count;

			deob.DeobfuscateMethodBegin(blocks);

			IList<Instruction> allInstructions;
			IList<ExceptionHandler> allExceptionHandlers;
			if (NeedsDispatchSelection(method))
				numRemovedLocals = SelectDispatchCandidate(method, blocks, cflowDeobfuscator,
					out allInstructions, out allExceptionHandlers);
			else {
				numRemovedLocals = RunBodyLocalPasses(blocks, cflowDeobfuscator);
				blocks.GetCode(out allInstructions, out allExceptionHandlers);
				DotNetUtils.RestoreBody(method, allInstructions, allExceptionHandlers);
			}

			if (isVerbose && numRemovedLocals > 0)
				Logger.v("Removed {0} unused local(s)", numRemovedLocals);
			int numRemovedInstructions = oldNumInstructions - method.Body.Instructions.Count;
			if (isVerbose && numRemovedInstructions > 0)
				Logger.v("Removed {0} dead instruction(s)", numRemovedInstructions);

			if (isVV) {
				Logger.Log(LoggerEvent.VeryVerbose, "Deobfuscated code:");
				Logger.Instance.Indent();
				methodPrinter.Print(LoggerEvent.VeryVerbose, allInstructions, allExceptionHandlers);
				Logger.Instance.DeIndent();
			}
		}

		/// <summary>
		///     Every body-local pass that follows <c>DeobfuscateMethodBegin</c>, in order. Returns the
		///     number of locals <c>OptimizeLocals</c> pruned.
		/// </summary>
		int RunBodyLocalPasses(Blocks blocks, BlocksCflowDeobfuscator cflowDeobfuscator) {
			int numRemovedLocals = RunControlFlowPasses(blocks, cflowDeobfuscator);
			RunFinalPasses(blocks);
			return numRemovedLocals;
		}

		/// <summary>
		///     The passes that shape control flow, and nothing else. Returns the number of locals
		///     <c>OptimizeLocals</c> pruned.
		///
		///     Split out from <see cref="RunFinalPasses"/> because these are run twice for some
		///     methods, over the same input — see <see cref="SelectDispatchCandidate"/>. Everything
		///     here is confined to the <c>Blocks</c> it is handed, so a candidate that loses costs
		///     nothing beyond the time it took to build.
		/// </summary>
		int RunControlFlowPasses(Blocks blocks, BlocksCflowDeobfuscator cflowDeobfuscator) {
			int numRemovedLocals = 0;
			if (options.ControlFlowDeobfuscation) {
				cflowDeobfuscator.Initialize(blocks);
				cflowDeobfuscator.Deobfuscate();
			}

			if (deob.DeobfuscateOther(blocks) && options.ControlFlowDeobfuscation)
				cflowDeobfuscator.Deobfuscate();

			if (options.ControlFlowDeobfuscation) {
				if (CanOptimizeLocals())
					numRemovedLocals = blocks.OptimizeLocals();
				blocks.RepartitionBlocks();
			}
			return numRemovedLocals;
		}

		/// <summary>
		///     The passes that must run exactly once per method, on the body that is actually kept.
		///
		///     Neither of these is confined to the <c>Blocks</c> it is handed. String decryption runs
		///     the target assembly's own decrypter — out of process, for the delegate and emulate
		///     decrypter types — so running it for a candidate that is then discarded both doubles
		///     that work and lets a decrypter carrying state between calls hand different strings to
		///     the body that survives. <c>DeobfuscateMethodEnd</c> is obfuscator-supplied and free to
		///     record whatever it likes about the method it just saw.
		/// </summary>
		void RunFinalPasses(Blocks blocks) {
			DeobfuscateStrings(blocks);
			deob.DeobfuscateMethodEnd(blocks);
		}

		/// <summary>
		///     Only a method that dispatches on a switch can be mis-resolved the way selection guards
		///     against, and building a second candidate costs a second run of every body-local pass — so
		///     everything else takes the single-candidate path, unchanged.
		///
		///     Reading the body as it stands before control flow deobfuscation is sound: no pass in the
		///     candidate region introduces a <c>switch</c>, they only resolve or delete them.
		/// </summary>
		bool NeedsDispatchSelection(MethodDef method) {
			if (!options.ControlFlowDeobfuscation)
				return false;
			foreach (var instr in method.Body.Instructions) {
				if (instr.OpCode.Code == Code.Switch)
					return true;
			}
			return false;
		}

		/// <summary>
		///     Produce the method both ways and keep the one whose state machine actually runs.
		///
		///     Candidate A resolves switch dispatch, candidate B does not; they are otherwise the
		///     identical pipeline over the identical normalized input, so whichever is selected is
		///     consistent with proxy fixing, string decryption, locals and exception handlers. A dispatch
		///     resolved to the wrong target produces IL that is type-safe, stack-balanced and not empty,
		///     and still loops forever — nothing short of tracing the finished method sees it, which is
		///     why the decision is made here rather than at the rewrite site, where three local
		///     heuristics have already failed.
		///
		///     Selection happens per method, before any module-wide liveness or helper-removal decision.
		///     That ordering is the point: an earlier attempt rolled a body back *after* those decisions
		///     had been made, which resurrected calls to proxy methods already committed for deletion and
		///     left tokens no decompiler could resolve.
		///
		///     Only the control-flow passes are run for both candidates. String decryption and
		///     <c>DeobfuscateMethodEnd</c> reach outside the method body, so they run once, on the
		///     candidate that won — see <see cref="RunFinalPasses"/>. Deciding before they run costs
		///     nothing: the question is whether resolving dispatch orphaned the method's exit, and
		///     only the control-flow passes can do that.
		/// </summary>
		int SelectDispatchCandidate(MethodDef method, Blocks normalized, BlocksCflowDeobfuscator cflowDeobfuscator,
				out IList<Instruction> allInstructions, out IList<ExceptionHandler> allExceptionHandlers) {
			// Commit normalization to the body first, so the snapshot is of the proxy-fixed input both
			// candidates start from. Snapshotting before this point would capture the body as it was
			// BEFORE DeobfuscateMethodBegin, and restoring that is what brings deleted proxies back.
			normalized.GetCode(out var normalizedInstructions, out var normalizedHandlers);
			DotNetUtils.RestoreBody(method, normalizedInstructions, normalizedHandlers);
			var input = MethodBodySnapshot.Capture(method);

			var resolved = new Blocks(method);
			int resolvedRemovedLocals = RunControlFlowPasses(resolved, cflowDeobfuscator);
			resolved.GetCode(out var resolvedInstructions, out var resolvedHandlers);
			DotNetUtils.RestoreBody(method, resolvedInstructions, resolvedHandlers);

			var selected = resolved;
			int numRemovedLocals = resolvedRemovedLocals;
			allInstructions = resolvedInstructions;
			allExceptionHandlers = resolvedHandlers;

			if (NeverTerminates(method)) {
				// A Loops verdict proves this method never exits. It does not say that resolving
				// dispatch is why. A method that legitimately never returns -- a message pump, a
				// `while (true) switch (...)` service dispatcher -- traces the same way whatever is
				// done to it, so rejecting on the resolved form alone would suppress correct
				// resolution and print a rejection naming a method that was never broken. Build the
				// unresolved form and only reject when IT terminates and the resolved one does not.
				input.Restore(method);
				var unresolved = new Blocks(method);
				cflowDeobfuscator.SuppressDispatchResolution = true;
				try {
					numRemovedLocals = RunControlFlowPasses(unresolved, cflowDeobfuscator);
				}
				finally {
					cflowDeobfuscator.SuppressDispatchResolution = false;
				}
				unresolved.GetCode(out allInstructions, out allExceptionHandlers);
				DotNetUtils.RestoreBody(method, allInstructions, allExceptionHandlers);

				if (NeverTerminates(method)) {
					// Both loop, so this is the method's own shape. Keep the resolved form, which is
					// the better output, and say nothing.
					selected = resolved;
					numRemovedLocals = resolvedRemovedLocals;
					allInstructions = resolvedInstructions;
					allExceptionHandlers = resolvedHandlers;
					DotNetUtils.RestoreBody(method, allInstructions, allExceptionHandlers);
				}
				else {
					selected = unresolved;
					numRejectedDispatchResolutions++;
					// Normal verbosity, and NAMED, for the same reason the summary below it is: a flat
					// rejection total can hide one method fixed and another newly broken in the same
					// run, so the identity is what a before/after comparison has to diff. A name only
					// visible under -v is a name the acceptance check does not see.
					Logger.n("Dispatch resolution rejected: {0} -- the resolved machine never exits, kept the unresolved form",
						Utils.RemoveNewlines(method));
				}
			}

			RunFinalPasses(selected);
			selected.GetCode(out allInstructions, out allExceptionHandlers);
			DotNetUtils.RestoreBody(method, allInstructions, allExceptionHandlers);
			return numRemovedLocals;
		}
		int numRejectedDispatchResolutions;

		/// <summary>
		///     Trace the completed candidate exactly the way the end-of-run gate does.
		///
		///     Only a <c>Loops</c> verdict rejects. <c>Undecidable</c> means the trace could not judge the
		///     method, and rejecting on that would discard good resolutions on no evidence.
		/// </summary>
		static bool NeverTerminates(MethodDef method) {
			try {
				return StateMachineTracer.Trace(new Blocks(method), method).Verdict == StateMachineTracerResult.Loops;
			}
			catch {
				return false;	// a diagnostic must never decide the pipeline by throwing
			}
		}

		bool HasNonEmptyBody(MethodDef method) => method.HasBody && method.Body.Instructions.Count > 0;

		void DeobfuscateStrings(Blocks blocks) {
			switch (options.StringDecrypterType) {
			case DecrypterType.None:
				break;

			case DecrypterType.Static:
				deob.DeobfuscateStrings(blocks);
				break;

			case DecrypterType.Delegate:
			case DecrypterType.Emulate:
				dynamicStringInliner.Decrypt(blocks);
				break;

			default:
				throw new ApplicationException($"Invalid string decrypter type '{options.StringDecrypterType}'");
			}
		}

		void RemoveNoInliningAttribute(MethodDef method) {
			method.IsNoInlining = false;
			for (int i = 0; i < method.CustomAttributes.Count; i++) {
				var cattr = method.CustomAttributes[i];
				if (cattr.TypeFullName != "System.Runtime.CompilerServices.MethodImplAttribute")
					continue;
				int options = 0;
				if (!GetMethodImplOptions(cattr, ref options))
					continue;
				if (options != 0 && options != (int)MethodImplAttributes.NoInlining)
					continue;
				method.CustomAttributes.RemoveAt(i);
				i--;
			}
		}

		static bool GetMethodImplOptions(CustomAttribute cattr, ref int value) {
			if (cattr.IsRawBlob)
				return false;
			if (cattr.ConstructorArguments.Count != 1)
				return false;
			if (cattr.ConstructorArguments[0].Type.ElementType != ElementType.I2 &&
				cattr.ConstructorArguments[0].Type.FullName != "System.Runtime.CompilerServices.MethodImplOptions")
				return false;

			var arg = cattr.ConstructorArguments[0].Value;
			if (arg is short) {
				value = (short)arg;
				return true;
			}
			if (arg is int) {
				value = (int)arg;
				return true;
			}

			return false;
		}

		public override string ToString() {
			if (options == null || options.Filename == null)
				return base.ToString();
			return options.Filename;
		}

		[Flags]
		enum SimpleDeobFlags {
			HasDeobfuscated = 0x1,
		}
		Dictionary<MethodDef, SimpleDeobFlags> simpleDeobfuscatorFlags = new Dictionary<MethodDef, SimpleDeobFlags>();
		bool Check(MethodDef method, SimpleDeobFlags flag) {
			if (method == null)
				return false;
			simpleDeobfuscatorFlags.TryGetValue(method, out var oldFlags);
			simpleDeobfuscatorFlags[method] = oldFlags | flag;
			return (oldFlags & flag) == flag;
		}
		bool Clear(MethodDef method, SimpleDeobFlags flag) {
			if (method == null)
				return false;
			if (!simpleDeobfuscatorFlags.TryGetValue(method, out var oldFlags))
				return false;
			simpleDeobfuscatorFlags[method] = oldFlags & ~flag;
			return true;
		}

		void Deobfuscate(MethodDef method, string msg, Action<Blocks> handler) {
			if (savedMethodBodies != null)
				savedMethodBodies.Save(method);

			Logger.v("{0}: {1} ({2:X8})", msg, Utils.RemoveNewlines(method), method.MDToken.ToUInt32());
			Logger.Instance.Indent();

			if (HasNonEmptyBody(method)) {
				try {
					var blocks = new Blocks(method);

					handler(blocks);

					blocks.GetCode(out var allInstructions, out var allExceptionHandlers);
					DotNetUtils.RestoreBody(method, allInstructions, allExceptionHandlers);
				}
				catch {
					Logger.v("Could not deobfuscate {0:X8}", method.MDToken.ToInt32());
				}
			}

			Logger.Instance.DeIndent();
		}

		void ISimpleDeobfuscator.MethodModified(MethodDef method) => Clear(method, SimpleDeobFlags.HasDeobfuscated);
		void ISimpleDeobfuscator.Deobfuscate(MethodDef method) => ((ISimpleDeobfuscator)this).Deobfuscate(method, 0);

		void ISimpleDeobfuscator.Deobfuscate(MethodDef method, SimpleDeobfuscatorFlags flags) {
			bool force = (flags & SimpleDeobfuscatorFlags.Force) != 0;
			if (method == null || (!force && Check(method, SimpleDeobFlags.HasDeobfuscated)))
				return;

			Deobfuscate(method, "Deobfuscating control flow", (blocks) => {
				bool disableNewCFCode = (flags & SimpleDeobfuscatorFlags.DisableConstantsFolderExtraInstrs) != 0;
				var cflowDeobfuscator = new BlocksCflowDeobfuscator(deob.BlocksDeobfuscators, disableNewCFCode);
				cflowDeobfuscator.Initialize(blocks);
				cflowDeobfuscator.Deobfuscate();
				blocks.RepartitionBlocks();
			});
		}

		void ISimpleDeobfuscator.DecryptStrings(MethodDef method, IDeobfuscator theDeob) =>
			Deobfuscate(method, "Static string decryption", (blocks) => theDeob.DeobfuscateStrings(blocks));

		void IDeobfuscatedFile.CreateAssemblyFile(byte[] data, string assemblyName, string extension) {
			if (extension == null)
				extension = ".dll";
			var baseDir = Utils.GetDirName(options.NewFilename);
			var newName = Path.Combine(baseDir, assemblyName + extension);
			Logger.n("Creating file {0}", newName);
			File.WriteAllBytes(newName, data);
		}

		void IDeobfuscatedFile.StringDecryptersAdded() => UpdateDynamicStringInliner();

		void IDeobfuscatedFile.SetDeobfuscator(IDeobfuscator deob) => this.deob = deob;

		public void Dispose() {
			DeobfuscateCleanUp();
			if (module != null)
				module.Dispose();
			if (deob != null)
				deob.Dispose();
			module = null;
			deob = null;
		}
	}
}
