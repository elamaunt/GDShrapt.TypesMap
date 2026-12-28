using System;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GDShrapt.TypesMap.Tests
{
    [TestClass]
    public class MetadataRegressionTests
    {
        private static readonly Lazy<GDAssemblyData> Data = new(() =>
            (Environment.GetEnvironmentVariable("GDSHRAPT_TEST_MANIFEST") is string path
                ? GDTypeHelper.ExtractTypeDatasFromFile(path)
                : GDTypeHelper.ExtractTypeDatasFromManifest())
            ?? throw new InvalidOperationException("Cannot load TypesMap data."));

        [TestMethod]
        [DataRow("AudioEffectInstance")]
        [DataRow("AudioEffectSpectrumAnalyzerInstance")]
        [DataRow("GodotInstance")]
        [DataRow("RDAccelerationStructureInstance")]
        public void RegisteredInstanceClassSurvivesExtraction(string name)
        {
            var types = Data.Value.TypeDatas!;
            Assert.IsTrue(types.ContainsKey(name), name);
            Assert.IsTrue(types[name].ContainsKey("Godot." + name), name);
        }

        [TestMethod]
        [DataRow("Basis", "is_orthonormal", "bool", "", false)]
        [DataRow("Vector2", "inverse", "Vector2", "", false)]
        [DataRow("Array", "make_read_only", "void", "", false)]
        [DataRow("Dictionary", "make_read_only", "void", "", false)]
        [DataRow("OpenXRExtensionWrapper", "_set_projection_layer_and_get_next_pointer", "int", "int", true)]
        [DataRow("OpenXRExtensionWrapper", "_set_spatial_container_create_info_and_get_next_pointer", "int", "RID,int", true)]
        [DataRow("OpenXRExtensionWrapper", "_set_spatial_container_views_locate_info_and_get_next_pointer", "int", "RID,int", true)]
        public void MethodPreservesScriptSignature(string type, string name, string result,
            string arguments, bool isVirtual)
        {
            var methods = Data.Value.TypeDatas![type].Values
                .SelectMany(t => t.MethodDatas!.Where(pair => pair.Key == name))
                .SelectMany(pair => pair.Value).ToArray();
            Assert.AreEqual(1, methods.Length, type + "." + name);
            var method = methods.Single();
            Assert.AreEqual(name, method.GDScriptName);
            Assert.AreEqual(result, method.GDScriptReturnTypeName);
            CollectionAssert.AreEqual(arguments.Split(',', StringSplitOptions.RemoveEmptyEntries),
                method.GDScriptParameterTypeNames);
            Assert.AreEqual(isVirtual, method.IsVirtual);
            Assert.IsFalse(method.IsStatic);
        }
    }
}
