using System.IO;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

// Сборка и подготовка сцены из командной строки:
// Unity -batchmode -quit -projectPath . -executeMethod BuildScript.SetupAndBuildLinux
public static class BuildScript
{
    const string ScenePath = "Assets/Scenes/Main.unity";

    [MenuItem("VoxelHuman/Setup Scene")]
    public static void SetupScene()
    {
        Directory.CreateDirectory("Assets/Scenes");
        Directory.CreateDirectory("Assets/Resources");
        if (AssetDatabase.LoadAssetAtPath<Material>("Assets/Resources/VoxelMat.mat") == null)
            AssetDatabase.CreateAsset(new Material(Shader.Find("Standard")),
                "Assets/Resources/VoxelMat.mat");
        var scene = EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects, NewSceneMode.Single);
        EditorSceneManager.SaveScene(scene, ScenePath);
        EditorBuildSettings.scenes = new[] { new EditorBuildSettingsScene(ScenePath, true) };
        PlayerSettings.companyName = "Kaktys";
        PlayerSettings.productName = "VoxelHuman";
        PlayerSettings.bundleVersion = "0.1";
        PlayerSettings.SetApplicationIdentifier(
            UnityEditor.Build.NamedBuildTarget.Android, "com.kaktys.voxelhuman");
        AssetDatabase.SaveAssets();
    }

    public static void SetupAndBuildLinux()
    {
        SetupScene();
        Directory.CreateDirectory("Builds/Linux");
        var report = BuildPipeline.BuildPlayer(new BuildPlayerOptions
        {
            scenes = new[] { ScenePath },
            locationPathName = "Builds/Linux/VoxelHuman",
            target = BuildTarget.StandaloneLinux64,
            options = BuildOptions.None,
        });
        Debug.Log("Build result: " + report.summary.result);
        if (report.summary.result != UnityEditor.Build.Reporting.BuildResult.Succeeded)
            EditorApplication.Exit(1);
    }
}
