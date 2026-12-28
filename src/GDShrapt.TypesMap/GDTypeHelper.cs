using Godot;
using Mono.Cecil;
using Mono.Cecil.Cil;
using System.Reflection;
using System.Text.Json;

namespace GDShrapt.TypesMap
{
    /// <summary>
    /// Provides methods for extracting and mapping GDScript type information to C# types.
    /// This is the main entry point for the GDShrapt.TypesMap library.
    /// </summary>
    public static partial class GDTypeHelper
    {
        internal static GDUnresolvedBundle? LastUnresolvedBundle { get; private set; }

        // Thread-safe caching for manifest data
        private static readonly object _manifestLock = new object();
        private static GDAssemblyData? _cachedManifestData;

        private static bool TryParseJsonFromManifest<T>(string fileName, out T? values) where T : class
        {
            var data = ReadManifestFile(fileName);

            if (data == null)
            {
                values = null;
                return false;
            }

            // Use case-insensitive deserialization to correctly map camelCase JSON to PascalCase C# properties
            values = JsonSerializer.Deserialize<T?>(data, CaseInsensitiveJsonOptions);
            return values != null;
        }

        private static string? ReadManifestFile(string name)
        {
            var assembly = typeof(GDTypeHelper).Assembly;

            try
            {
                var stream = assembly.GetManifestResourceStream($"GDShrapt.TypesMap.Files.{name}");

                if (stream == null)
                    return null;

                using (stream)
                {
                    var reader = new StreamReader(stream);
                    return reader.ReadToEnd();
                }
            }
            catch (Exception) when (IsIOException())
            {
                return null;
            }

            static bool IsIOException() => true;
        }

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = false
        };

        private static readonly JsonSerializerOptions CaseInsensitiveJsonOptions = new()
        {
            PropertyNameCaseInsensitive = true
        };

        /// <summary>
        /// Extracts type data from the embedded manifest (AssemblyData.json).
        /// This method works without requiring Godot runtime and is the preferred
        /// method for standalone/CLI usage.
        /// Thread-safe: uses caching with double-check locking.
        /// </summary>
        /// <returns>The extracted assembly data, or null if the manifest cannot be loaded.</returns>
        public static GDAssemblyData? ExtractTypeDatasFromManifest()
        {
            // Fast path: already cached
            if (_cachedManifestData != null)
                return _cachedManifestData;

            lock (_manifestLock)
            {
                // Double-check after acquiring lock
                if (_cachedManifestData != null)
                    return _cachedManifestData;

                TryParseJsonFromManifest<GDAssemblyData>("AssemblyData.json", out var data);

                if (data != null)
                {
                    NormalizeGDScriptTypeNames(data);

                    if (data.Metadata == null)
                    {
                        data.Metadata = new GDAssemblyMetadata { Source = "Manifest" };
                    }
                    else
                    {
                        data.Metadata.Source = "Manifest";
                    }

                    // Apply embedded globals to override/extend the loaded data
                    // This ensures runtime code changes take effect without regenerating JSON
                    if (data.GlobalData != null)
                    {
                        AddEmbeddedGlobalEnums(data.GlobalData.Enums);
                        AddEmbeddedGlobalMethods(data.GlobalData.MethodDatas);
                        AddEmbeddedGlobalConstants(data.GlobalData.Constants);
                        AddEmbeddedGlobalTypes(data.GlobalData.GlobalTypes);
                        AddEmbeddedGDScriptMethods(data.GlobalData.MethodDatas);
                        data.GlobalData.BuildEnumsConstants();
                    }

                    // Add builtin types (Vector2, Color, Array, etc.) with their methods
                    if (data.TypeDatas != null)
                    {
                        AddEmbeddedBuiltinTypes(data.TypeDatas, data.Metadata.GodotVersion);
                    }

                    // Apply type inference metadata from embedded JSON
                    ApplyTypeInferenceMetadata(data);

                    // Apply documentation from embedded JSON
                    ApplyDocumentationData(data);
                }

                _cachedManifestData = data;
                return data;
            }
        }

        /// <summary>
        /// Resets the manifest cache. For testing purposes only.
        /// </summary>
        internal static void ResetManifestCache()
        {
            lock (_manifestLock)
            {
                _cachedManifestData = null;
            }
        }

        /// <summary>
        /// Extracts type data from a JSON file at the specified path.
        /// </summary>
        /// <param name="filePath">Path to the JSON file containing assembly data.</param>
        /// <returns>The extracted assembly data, or null if the file cannot be loaded.</returns>
        public static GDAssemblyData? ExtractTypeDatasFromFile(string filePath)
        {
            if (string.IsNullOrEmpty(filePath))
                throw new ArgumentNullException(nameof(filePath));

            if (!File.Exists(filePath))
                return null;

            try
            {
                var json = File.ReadAllText(filePath);
                var data = JsonSerializer.Deserialize<GDAssemblyData>(json);

                if (data != null)
                {
                    NormalizeGDScriptTypeNames(data);

                    if (data.Metadata == null)
                    {
                        data.Metadata = new GDAssemblyMetadata();
                    }

                    data.Metadata.Source = "File";
                    data.Metadata.SourcePath = filePath;
                }

                return data;
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>
        /// Extracts type data directly from the GodotSharp assembly at runtime.
        /// This method requires Godot runtime and uses reflection and IL inspection.
        /// </summary>
        /// <returns>The extracted assembly data.</returns>
        public static GDAssemblyData ExtractTypeDatasFromAssembly()
        {
            return ExtractDataFromAssembly();
        }

        /// <summary>
        /// Saves assembly data to a JSON file.
        /// </summary>
        /// <param name="data">The assembly data to save.</param>
        /// <param name="filePath">
        /// Path to save the file. If null or empty, saves to "AssemblyData.json"
        /// in the same directory as the executing assembly.
        /// </param>
        public static void SaveAssemblyDataToFile(GDAssemblyData data, string? filePath = null)
        {
            if (data == null)
                throw new ArgumentNullException(nameof(data));

            if (string.IsNullOrEmpty(filePath))
            {
                filePath = GetDefaultSavePath();
            }

            var directory = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var json = JsonSerializer.Serialize(data, JsonOptions);
            File.WriteAllText(filePath, json);
        }

        /// <summary>
        /// Gets the default path for saving assembly data.
        /// </summary>
        /// <returns>Path to AssemblyData.json next to the executing assembly.</returns>
        public static string GetDefaultSavePath()
        {
            var assembly = typeof(GDTypeHelper).Assembly;
            var dir = Path.GetDirectoryName(assembly.Location) ?? ".";
            return Path.Combine(dir, "AssemblyData.json");
        }

        private static GDAssemblyData ExtractDataFromAssembly()
        {
            var assembly = Assembly.Load("GodotSharp");
            var definition = AssemblyDefinition.ReadAssembly(assembly.Location);
            var types = assembly.ExportedTypes.ToArray();

            // Map each type to its AssemblyDefinition for Cecil IL inspection
            var typeDefinitions = new Dictionary<Type, AssemblyDefinition>();
            foreach (var t in types)
                typeDefinitions[t] = definition;

            // Also load editor types (EditorPlugin, EditorInspectorPlugin, etc.)
            try
            {
				var editorAssembly = Assembly.Load("GodotSharpEditor");
                var editorLocation = editorAssembly.Location;

                // Location can be null/empty for in-memory assemblies.
                // Fall back to looking next to GodotSharp.dll.
                if (string.IsNullOrEmpty(editorLocation))
                {
                    var mainDir = Path.GetDirectoryName(assembly.Location);
                    if (!string.IsNullOrEmpty(mainDir))
                    {
                        var candidate = Path.Combine(mainDir, "GodotSharpEditor.dll");
                        if (File.Exists(candidate))
                            editorLocation = candidate;
                    }
                }

                if (!string.IsNullOrEmpty(editorLocation))
                {
                    var editorDefinition = AssemblyDefinition.ReadAssembly(editorLocation);
                    var editorTypes = editorAssembly.ExportedTypes.ToArray();
                    foreach (var t in editorTypes)
                        typeDefinitions[t] = editorDefinition;
                    types = types.Concat(editorTypes).ToArray();
					GD.Print($"Combined with GodotSharpEditor types");
                }
            }
            catch (Exception ex)
            {
				GD.Print($"GodotSharpEditor types are not generated!");
				GD.Print(ex);
                // Editor assembly not available in runtime context
            }

            var typeDatas = new Dictionary<string, Dictionary<string, GDTypeData>>();
            var globalData = new GDGlobalData();

            AddEmbeddedGlobalEnums(globalData.Enums);
            AddEmbeddedGlobalMethods(globalData.MethodDatas);
            AddEmbeddedGlobalConstants(globalData.Constants);
            AddEmbeddedGlobalTypes(globalData.GlobalTypes);
            AddEmbeddedGDScriptMethods(globalData.MethodDatas);

            var unresolvedBundle = new GDUnresolvedBundle();

            var manualMappedGlobalTypes = new HashSet<Type>
            {
                typeof(Mathf),
                typeof(GD)
            };

            for (int i = 0; i < types.Length; i++)
            {
                var t = types[i];

                if (t.Name.EndsWith("Instance", StringComparison.Ordinal) && !ClassDB.ClassExists(GetGodotTypeName(t)))
                    continue;

                string name = GetGodotTypeName(t);

                if (!typeDatas.TryGetValue(name, out var dict))
                    typeDatas[name] = dict = new Dictionary<string, GDTypeData>();

                var typeDefinition = typeDefinitions.TryGetValue(t, out var td) ? td : definition;
                dict.Add(t.FullName!, ExtractTypeData(globalData, name, typeDefinition, t, unresolvedBundle, manualMappedGlobalTypes));
            }

            // Add builtin types (Vector2, Color, Array, etc.) with their methods
            var version = Engine.GetVersionInfo()["string"].AsString();
            AddEmbeddedBuiltinTypes(typeDatas, version);

            globalData.BuildEnumsConstants();

            LastUnresolvedBundle = unresolvedBundle;

            var metadata = new GDAssemblyMetadata
            {
                GodotVersion = version,
                DataFormatVersion = 1,
                ExtractedAt = DateTime.UtcNow,
                Source = "Assembly"
            };

            return new GDAssemblyData(metadata, globalData, typeDatas);
        }

        private static GDTypeData ExtractTypeData(GDGlobalData globalData, string godotTypeName, AssemblyDefinition definition, Type type, GDUnresolvedBundle bundle, HashSet<Type> manualMappedGlobalTypes)
        {
            var methodDatas = ExtractMethods(godotTypeName, definition, type);
            var propertyDatas = ExtractProperties(definition, type);
            var signalDatas = ExtractSignals(definition, type);
            var enums = ExtractEnums(godotTypeName, type, bundle);
            var constants = ExtractConstants(definition, godotTypeName, type, bundle);

            if (manualMappedGlobalTypes.Contains(type))
            {
                foreach (var item in constants)
                    globalData.Constants.Add(item.Key, item.Value);

                foreach (var item in methodDatas)
                {
                    if (!globalData.MethodDatas.TryAdd(item.Key, item.Value))
                    {
                        var list = globalData.MethodDatas[item.Key];
                        list.AddRange(item.Value);
                    }
                }

                foreach (var item in propertyDatas)
                    globalData.PropertyDatas.Add(item.Key, item.Value);

                foreach (var item in enums)
                {
                    if (globalData.Enums.TryGetValue(item.Key, out var list))
                    {
                        list.Add(item.Value);
                    }
                    else
                    {
                        globalData.Enums.Add(item.Key, new List<GDEnumTypeInfo>() { item.Value });
                    }
                }
            }

            return new GDTypeData(godotTypeName, type, methodDatas, propertyDatas, signalDatas, enums, constants);
        }

        private static Dictionary<string, List<GDMethodData>> ExtractMethods(string godotTypeName, AssemblyDefinition definition, Type type)
        {
            var methodNamesType = type.GetNestedType("MethodName");

            if (methodNamesType == null)
                return new Dictionary<string, List<GDMethodData>>();

            var methodNameTypeDefinition = definition.MainModule.GetType(methodNamesType.DeclaringType!.FullName + "/MethodName");
            var constructorBody = methodNameTypeDefinition.Methods.FirstOrDefault(m => m.Name == ".cctor")?.Body;

            if (constructorBody == null)
                return new Dictionary<string, List<GDMethodData>>();

            var methods = type.GetMethods();
            var methodDatas = new Dictionary<string, List<GDMethodData>>();

            string? loadedString = null;

            foreach (Instruction instruction in constructorBody.Instructions)
            {
                if (instruction.OpCode.Name == "ldstr" && instruction.Operand is string value)
                {
                    loadedString = value;
                }
                else if (instruction.OpCode.Name == "stsfld" && instruction.Operand is FieldReference operand)
                {
                    if (loadedString == null)
                        continue;

                    if (methodDatas.ContainsKey(loadedString))
                    {
                        GD.Print($"Key already handled for C# godot's method name: '{loadedString}', Type name: '{godotTypeName}'");
                    }
                    else
                    {
                        var list = methods.Where(x => x.Name == operand.Name).Select(x => new GDMethodData(loadedString, x)).ToList();
                        methodDatas.Add(loadedString, list);
                    }

                    loadedString = null;
                }
            }

            if (godotTypeName == "OpenXRExtensionWrapper")
                AddOpenXRPointerMethods(methodDatas);

            return methodDatas;
        }

        private static Dictionary<string, GDPropertyData> ExtractProperties(AssemblyDefinition definition, Type type)
        {
            var propertyNamesType = type.GetNestedType("PropertyName");

            if (propertyNamesType == null)
                return new Dictionary<string, GDPropertyData>();

            var methodNameTypeDefinition = definition.MainModule.GetType(propertyNamesType.DeclaringType!.FullName + "/PropertyName");
            var constructorBody = methodNameTypeDefinition.Methods.FirstOrDefault(m => m.Name == ".cctor")?.Body;

            if (constructorBody == null)
                return new Dictionary<string, GDPropertyData>();

            var properties = type.GetProperties();
            var propertyDatas = new Dictionary<string, GDPropertyData>();

            string? loadedString = null;

            foreach (Instruction instruction in constructorBody.Instructions)
            {
                if (instruction.OpCode.Name == "ldstr" && instruction.Operand is string value)
                {
                    loadedString = value;
                }
                else if (instruction.OpCode.Name == "stsfld" && instruction.Operand is FieldReference operand)
                {
                    if (loadedString == null)
                        continue;

                    var property = properties.FirstOrDefault(x => x.Name == operand.Name);
                    if (property != null)
                    {
                        propertyDatas.Add(loadedString, new GDPropertyData(loadedString, property));
                    }

                    loadedString = null;
                }
            }

            return propertyDatas;
        }

        private static Dictionary<string, GDSignalData> ExtractSignals(AssemblyDefinition definition, Type type)
        {
            var signalsNamesType = type.GetNestedType("SignalName");

            if (signalsNamesType == null)
                return new Dictionary<string, GDSignalData>();

            var methodNameTypeDefinition = definition.MainModule.GetType(signalsNamesType.DeclaringType!.FullName + "/SignalName");
            var constructorBody = methodNameTypeDefinition.Methods.FirstOrDefault(m => m.Name == ".cctor")?.Body;

            if (constructorBody == null)
                return new Dictionary<string, GDSignalData>();

            var events = type.GetEvents();
            var signalDatas = new Dictionary<string, GDSignalData>();

            string? loadedString = null;

            foreach (Instruction instruction in constructorBody.Instructions)
            {
                if (instruction.OpCode.Name == "ldstr" && instruction.Operand is string value)
                {
                    loadedString = value;
                }
                else if (instruction.OpCode.Name == "stsfld" && instruction.Operand is FieldReference operand)
                {
                    if (loadedString == null)
                        continue;

                    var eventInfo = events.FirstOrDefault(x => x.Name == operand.Name);
                    if (eventInfo != null)
                    {
                        signalDatas.Add(loadedString, new GDSignalData(operand.Name, eventInfo));
                    }

                    loadedString = null;
                }
            }

            return signalDatas;
        }

        private static Dictionary<string, GDEnumTypeInfo> ExtractEnums(string godotTypeName, Type type, GDUnresolvedBundle bundle)
        {
            var enums = new Dictionary<string, GDEnumTypeInfo>();

            var godotEnums = ClassDB.ClassGetEnumList(godotTypeName, true);

            for (int i = 0; i < godotEnums.Length; i++)
            {
                var godotEnum = godotEnums[i];

                var dotnetEnum = GetNestedType(type, godotEnum) ?? GetNestedType(type, godotEnum + "Enum")!;

                if (dotnetEnum == null)
                {
                    if (!type.Name.EndsWith("Instance", StringComparison.Ordinal))
                    {
                        bundle.AddEnumIgnore(godotTypeName, godotEnum);
                    }
                    continue;
                }

                var godotConstants = ClassDB.ClassGetEnumConstants(godotTypeName, godotEnum, true);
                var dotnetValues = Enum.GetValues(dotnetEnum);

                enums.Add(godotEnum, new GDEnumTypeInfo(godotTypeName, dotnetEnum, godotConstants, dotnetValues));
            }

            return enums;
        }

        private static Dictionary<string, GDConstantInfo> ExtractConstants(AssemblyDefinition definition, string godotTypeName, Type type, GDUnresolvedBundle bundle)
        {
            var constants = new Dictionary<string, GDConstantInfo>();
            string[] godotConstants;

            if (type.IsEnum)
            {
                var enumValues = Enum.GetValues(type);
                var dotNetConstants = enumValues.Cast<object>().Select(x => x.ToString()!).ToArray();

                var declaring = type.DeclaringType;

                if (declaring == null)
                {
                    bundle.AddGlobalEnumIgnore(godotTypeName, type);
                    return constants;
                }

                var declaringTypeName = declaring.GetGodotTypeName();

                if (!ClassDB.ClassExists(declaringTypeName))
                    return constants;

                godotConstants = ClassDB.ClassGetEnumConstants(declaringTypeName, godotTypeName, true);

                if (dotNetConstants.Length != godotConstants.Length)
                {
                    return constants;
                }

                for (int i = 0; i < dotNetConstants.Length; i++)
                {
                    var info = new GDConstantInfo(godotConstants[i], dotNetConstants[i], type.BaseType ?? typeof(long), type);
                    info.IntValue = Convert.ToInt64(enumValues.GetValue(i));
                    constants.Add(godotConstants[i], info);
                }
            }
            else
            {
                godotConstants = GetGodotConstants(godotTypeName);
                var dotNetConstants = type.GetAllPublicConstants().ToArray();

                if (dotNetConstants.Length != godotConstants.Length)
                {
                    bundle.AddConstantsTypeIgnore(godotTypeName, type);
                    return constants;
                }

                for (int i = 0; i < dotNetConstants.Length; i++)
                {
                    var info = new GDConstantInfo(godotConstants[i], dotNetConstants[i].Name, dotNetConstants[i].FieldType, type);

                    try
                    {
                        var rawValue = dotNetConstants[i].GetRawConstantValue();
                        if (rawValue != null)
                            info.IntValue = Convert.ToInt64(rawValue);
                    }
                    catch { }

                    constants.Add(godotConstants[i], info);
                }
            }

            return constants;
        }

        private static string[] GetGodotConstants(string godotTypeName)
        {
            // Reflected helpers and delegates are not necessarily engine classes.
            if (!ClassDB.ClassExists(godotTypeName))
                return Array.Empty<string>();

            var constants = ClassDB.ClassGetIntegerConstantList(godotTypeName, true);
            var enums = ClassDB.ClassGetEnumList(godotTypeName, true);
            return constants.Except(enums.SelectMany(x => ClassDB.ClassGetEnumConstants(godotTypeName, x, true)).ToArray()).ToArray();
        }

        private static void Add(Dictionary<string, List<GDEnumTypeInfo>> dictionary, string enumName, GDEnumTypeInfo typeInfo)
        {
            if (dictionary.TryGetValue(enumName, out var list))
            {
                list.Add(typeInfo);
            }
            else
            {
                dictionary.Add(enumName, new List<GDEnumTypeInfo>() { typeInfo });
            }
        }

        private static Type? GetNestedType(Type type, string name)
        {
            return type.GetNestedTypes().FirstOrDefault(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// Gets the GDScript type name for a .NET type.
        /// </summary>
        /// <param name="type">The .NET type.</param>
        /// <returns>The corresponding GDScript type name.</returns>
        public static string GetGodotTypeName(this Type type)
        {
            var name = type.Name;

            if (type.IsEnum)
            {
                if (name.EndsWith("enum", StringComparison.OrdinalIgnoreCase))
                    name = name.Substring(0, name.Length - "enum".Length);

                var declaringType = type.DeclaringType;

                if (declaringType != null)
                {
                    var declaringTypeName = declaringType.GetGodotTypeName();

                    var enums = ClassDB.ClassGetEnumList(declaringTypeName, true);
                    var first = enums?.FirstOrDefault(x => x.Equals(name, StringComparison.OrdinalIgnoreCase));

                    if (first != null)
                        name = first;
                }
            }

            if (type.IsDefined(typeof(GodotClassNameAttribute), false))
            {
                var attr = type.GetCustomAttribute<GodotClassNameAttribute>(false);
                name = attr!.Name;
            }

            return name;
        }

        /// <summary>
        /// Determines whether the specified type is static.
        /// </summary>
        /// <param name="type">The type to check.</param>
        /// <returns>True if the type is static; otherwise, false.</returns>
        public static bool IsStatic(this Type type)
        {
            return type.IsAbstract && type.IsSealed;
        }

        /// <summary>
        /// Gets all public constant fields declared on the specified type.
        /// </summary>
        /// <param name="type">The type to inspect.</param>
        /// <returns>A list of constant field infos.</returns>
        public static List<FieldInfo> GetAllPublicConstants(this Type type)
        {
            return type.GetFields(BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy)
                .Where(fi => fi.IsLiteral && !fi.IsInitOnly && fi.DeclaringType == type)
                .ToList();
        }

        /// <summary>
        /// Applies type inference metadata from embedded TypeInferenceMetadata.json.
        /// This enriches method and parameter data with semantic information for type inference.
        /// </summary>
        private static void ApplyTypeInferenceMetadata(GDAssemblyData data)
        {
            if (!TryParseJsonFromManifest<Dictionary<string, TypeInferenceTypeMetadata>>("TypeInferenceMetadata.json", out var metadata))
                return;

            if (metadata == null || data.TypeDatas == null)
                return;

            foreach (var (typeName, typeMetadata) in metadata)
            {
                // Find the type in TypeDatas (could be under different keys)
                GDTypeData? typeData = null;

                if (data.TypeDatas.TryGetValue(typeName, out var typeDict) && typeDict.Count > 0)
                {
                    typeData = typeDict.Values.FirstOrDefault();
                }

                if (typeData == null)
                    continue;

                if (typeMetadata.Methods == null || typeData.MethodDatas == null)
                    continue;

                foreach (var (methodName, methodMetadata) in typeMetadata.Methods)
                {
                    if (!typeData.MethodDatas.TryGetValue(methodName, out var methodList) || methodList == null || methodList.Count == 0)
                        continue;

                    // Apply to all overloads
                    foreach (var methodData in methodList)
                    {
                        // Apply callable metadata to parameter
                        if (methodMetadata.Callable != null && methodData.Parameters != null)
                        {
                            var paramIndex = methodMetadata.Callable.ParameterIndex;
                            if (paramIndex >= 0 && paramIndex < methodData.Parameters.Length)
                            {
                                var param = methodData.Parameters[paramIndex];
                                param.CallableReceivesType = methodMetadata.Callable.ReceivesType;
                                param.CallableReturnsType = methodMetadata.Callable.ReturnsType;
                                param.CallableParameterCount = methodMetadata.Callable.ParameterCount;
                            }
                        }

                        // Apply return type role
                        if (methodMetadata.ReturnTypeRole != null)
                        {
                            methodData.ReturnTypeRole = methodMetadata.ReturnTypeRole;
                        }

                        // Apply merge strategy
                        if (methodMetadata.MergeTypeStrategy != null)
                        {
                            methodData.MergeTypeStrategy = methodMetadata.MergeTypeStrategy;
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Applies documentation data from embedded DocumentationData.json.
        /// This enriches types, methods, properties, signals, constants and enums with description text.
        /// </summary>
        private static void ApplyDocumentationData(GDAssemblyData data)
        {
            if (!TryParseJsonFromManifest<GDDocumentationData>("DocumentationData.json", out var docData))
                return;

            if (docData == null)
                return;

            // Apply type-level documentation
            if (docData.Types != null && data.TypeDatas != null)
            {
                foreach (var (typeName, typeDocs) in docData.Types)
                {
                    if (!data.TypeDatas.TryGetValue(typeName, out var typeDict) || typeDict == null)
                        continue;

                    foreach (var typeData in typeDict.Values)
                    {
                        typeData.BriefDescription = typeDocs.Brief;
                        typeData.Description = typeDocs.Description;

                        // Methods
                        if (typeDocs.Methods != null && typeData.MethodDatas != null)
                        {
                            foreach (var (methodName, methodDesc) in typeDocs.Methods)
                            {
                                if (typeData.MethodDatas.TryGetValue(methodName, out var methodList) && methodList != null)
                                {
                                    foreach (var method in methodList)
                                        method.Description = methodDesc;
                                }
                            }
                        }

                        // Properties
                        if (typeDocs.Properties != null && typeData.PropertyDatas != null)
                        {
                            foreach (var (propName, propDesc) in typeDocs.Properties)
                            {
                                if (typeData.PropertyDatas.TryGetValue(propName, out var prop) && prop != null)
                                    prop.Description = propDesc;
                            }
                        }

                        // Signals
                        if (typeDocs.Signals != null && typeData.SignalDatas != null)
                        {
                            foreach (var (signalName, signalDesc) in typeDocs.Signals)
                            {
                                if (typeData.SignalDatas.TryGetValue(signalName, out var signal) && signal != null)
                                    signal.Description = signalDesc;
                            }
                        }

                        // Constants
                        if (typeDocs.Constants != null && typeData.Constants != null)
                        {
                            foreach (var (constName, constDesc) in typeDocs.Constants)
                            {
                                if (typeData.Constants.TryGetValue(constName, out var constant) && constant != null)
                                    constant.Description = constDesc;
                            }
                        }

                        // Enums
                        if (typeDocs.Enums != null && typeData.Enums != null)
                        {
                            foreach (var (enumName, enumDesc) in typeDocs.Enums)
                            {
                                if (typeData.Enums.TryGetValue(enumName, out var enumInfo) && enumInfo != null)
                                    enumInfo.Description = enumDesc;
                            }
                        }
                    }
                }
            }

            // Apply global function documentation
            if (docData.GlobalFunctions != null && data.GlobalData?.MethodDatas != null)
            {
                foreach (var (funcName, funcDesc) in docData.GlobalFunctions)
                {
                    if (data.GlobalData.MethodDatas.TryGetValue(funcName, out var methodList) && methodList != null)
                    {
                        foreach (var method in methodList)
                            method.Description = funcDesc;
                    }
                }
            }

            // Apply global constant documentation
            if (docData.GlobalConstants != null && data.GlobalData?.Constants != null)
            {
                foreach (var (constName, constDesc) in docData.GlobalConstants)
                {
                    if (data.GlobalData.Constants.TryGetValue(constName, out var constant) && constant != null)
                        constant.Description = constDesc;
                }
            }

            // Apply global enum documentation
            if (docData.GlobalEnums != null && data.GlobalData?.Enums != null)
            {
                foreach (var (enumName, enumDesc) in docData.GlobalEnums)
                {
                    if (data.GlobalData.Enums.TryGetValue(enumName, out var enumList) && enumList != null)
                    {
                        foreach (var enumInfo in enumList)
                            enumInfo.Description = enumDesc;
                    }
                }
            }
        }

        // Internal classes for deserializing TypeInferenceMetadata.json
        private class TypeInferenceTypeMetadata
        {
            public Dictionary<string, TypeInferenceMethodMetadata>? Methods { get; set; }
        }

        private class TypeInferenceMethodMetadata
        {
            public TypeInferenceCallableMetadata? Callable { get; set; }
            public string? ReturnTypeRole { get; set; }
            public string? MergeTypeStrategy { get; set; }
        }

        private class TypeInferenceCallableMetadata
        {
            public int ParameterIndex { get; set; }
            public string? ReceivesType { get; set; }
            public string? ReturnsType { get; set; }
            public int? ParameterCount { get; set; }
        }

        /// <summary>
        /// Normalizes a C# type name to its GDScript equivalent.
        /// Handles scalar types (Int64→int, Single→float, etc.) and
        /// array types (Int64[]→PackedInt64Array, Byte[]→PackedByteArray, etc.).
        /// </summary>
        public static string NormalizeCSharpTypeName(string typeName)
        {
            if (typeName == "GodotObject") return "Object";

            if (typeName == "Int64") return "int";
            if (typeName == "Int32") return "int";
            if (typeName == "Byte") return "int";
            if (typeName == "Single") return "float";
            if (typeName == "Double") return "float";
            if (typeName == "Boolean") return "bool";

            return typeName switch
            {
                "Byte[]" => "PackedByteArray",
                "Int32[]" => "PackedInt32Array",
                "Int64[]" => "PackedInt64Array",
                "Single[]" => "PackedFloat32Array",
                "Double[]" => "PackedFloat64Array",
                "String[]" => "PackedStringArray",
                "Vector2[]" => "PackedVector2Array",
                "Vector3[]" => "PackedVector3Array",
                "Vector4[]" => "PackedVector4Array",
                "Color[]" => "PackedColorArray",
                "Object[]" => "Array",
                "Variant[]" => "Array",
                _ => typeName,
            };
        }

        /// <summary>
        /// Post-processes deserialized AssemblyData to normalize all GDScript type names
        /// that may contain raw C# type notation (e.g., "Int64[]" instead of "PackedInt64Array").
        /// </summary>
        public static void NormalizeGDScriptTypeNames(GDAssemblyData data)
        {
            if (data == null) return;

            if (data.TypeDatas != null)
            {
                foreach (var typeVariants in data.TypeDatas.Values)
                {
                    foreach (var typeData in typeVariants.Values)
                    {
                        NormalizeTypeData(typeData);
                    }
                }
            }

            if (data.GlobalData != null)
            {
                NormalizeGlobalData(data.GlobalData);
            }
        }

        private static void NormalizeTypeData(GDTypeData typeData)
        {
            if (typeData.GDScriptBaseTypeName != null)
                typeData.GDScriptBaseTypeName = NormalizeCSharpTypeName(typeData.GDScriptBaseTypeName);

            if (typeData.MethodDatas != null)
            {
                foreach (var methods in typeData.MethodDatas.Values)
                {
                    foreach (var method in methods)
                        NormalizeMethodData(method);
                }
            }

            if (typeData.PropertyDatas != null)
            {
                foreach (var kvp in typeData.PropertyDatas)
                {
                    if (kvp.Value.GDScriptName != kvp.Key)
                        kvp.Value.GDScriptName = kvp.Key;

                    if (kvp.Value.GDScriptTypeName != null)
                        kvp.Value.GDScriptTypeName = NormalizeCSharpTypeName(kvp.Value.GDScriptTypeName);
                }
            }

            if (typeData.SignalDatas != null)
            {
                foreach (var kvp in typeData.SignalDatas)
                {
                    if (kvp.Value.GDScriptName != kvp.Key)
                        kvp.Value.GDScriptName = kvp.Key;
                }
            }
        }

        private static void NormalizeMethodData(GDMethodData method)
        {
            if (method.GDScriptReturnTypeName != null)
                method.GDScriptReturnTypeName = NormalizeCSharpTypeName(method.GDScriptReturnTypeName);

            if (method.GDScriptParameterTypeNames != null)
            {
                for (int i = 0; i < method.GDScriptParameterTypeNames.Length; i++)
                {
                    if (method.GDScriptParameterTypeNames[i] != null)
                        method.GDScriptParameterTypeNames[i] = NormalizeCSharpTypeName(method.GDScriptParameterTypeNames[i]);
                }
            }

            if (method.Parameters != null)
            {
                foreach (var param in method.Parameters)
                {
                    if (param.GDScriptTypeName != null)
                        param.GDScriptTypeName = NormalizeCSharpTypeName(param.GDScriptTypeName);
                }
            }
        }

        private static void NormalizeGlobalData(GDGlobalData globalData)
        {
            if (globalData.MethodDatas != null)
            {
                foreach (var methods in globalData.MethodDatas.Values)
                {
                    foreach (var method in methods)
                        NormalizeMethodData(method);
                }
            }

            if (globalData.PropertyDatas != null)
            {
                foreach (var kvp in globalData.PropertyDatas)
                {
                    if (kvp.Value.GDScriptName != kvp.Key)
                        kvp.Value.GDScriptName = kvp.Key;

                    if (kvp.Value.GDScriptTypeName != null)
                        kvp.Value.GDScriptTypeName = NormalizeCSharpTypeName(kvp.Value.GDScriptTypeName);
                }
            }
        }
    }
}
