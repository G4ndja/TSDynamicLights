using System;
using System.IO;
using UnityEditor;
using UnityEngine;

public static class BuildDynamicLightsBundle
{
    public static void Build()
    {
        const string shader = "Assets/Shaders/DynamicLights.shader";
        const string compute = "Assets/Shaders/DynamicLightsCull.compute";
        var asset = AssetDatabase.LoadAssetAtPath<Shader>(shader);
        if (asset == null || ShaderUtil.ShaderHasError(asset))
            throw new InvalidOperationException("Dynamic Lights shader failed to compile.");
        var computeAsset = AssetDatabase.LoadAssetAtPath<ComputeShader>(compute);
        if (computeAsset == null || !computeAsset.HasKernel("CullToCubeFaces"))
            throw new InvalidOperationException("Dynamic Lights board cull compute shader failed to compile.");

        string output = Path.GetFullPath(Path.Combine(Application.dataPath, "../../assets/bundles"));
        Directory.CreateDirectory(output);
        var bundle = new AssetBundleBuild
        {
            assetBundleName = "tsdynamiclights_shaders.bundle",
            assetNames = new[] { shader, compute }
        };
        if (BuildPipeline.BuildAssetBundles(output, new[] { bundle }, BuildAssetBundleOptions.ChunkBasedCompression,
                BuildTarget.StandaloneWindows64) == null)
            throw new InvalidOperationException("Dynamic Lights shader bundle was not built.");
    }
}
