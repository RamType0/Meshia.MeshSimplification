using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using NUnit.Framework;
using Unity.Burst;
using UnityEditor;
using PackageInfo = UnityEditor.PackageManager.PackageInfo;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Meshia.MeshSimplification.Performance
{
    public class MeshSimplificationPerformance
    {
        private const string AkaneAssetPath = "Assets/MeshPerformance/Akane.fbx";
        private const int WarmupCount = 5;
        private const int SampleCount = 15;

        [Serializable]
        private sealed class Report
        {
            public string unity;
            public string burst;
            public bool burstEnabled;
            public int warmups;
            public Measurement[] cases;
        }

        [Serializable]
        private sealed class Measurement
        {
            public string name;
            public int meshCount;
            public int unchangedMeshCount;
            public int inputBlendShapes;
            public int inputBindPoses;
            public int inputTriangles;
            public int targetTriangles;
            public int actualTriangles;
            public double[] milliseconds;
            public double surfaceRms;
            public double sampledSurfaceMax;
        }

        [Test]
        public void MeasureWarmSimplification()
        {
            bool burstEnabled = BurstCompiler.IsEnabled;
            Assert.That(burstEnabled, Is.True, "Burst must be enabled for this benchmark.");
            // The compiler assembly does not necessarily map back to the registered Burst package.
            string burstVersion = PackageInfo.GetAllRegisteredPackages()
                .FirstOrDefault(package => package.name == "com.unity.burst")?.version;
            Assert.That(burstVersion, Is.Not.Null.And.Not.Empty, "Could not determine the registered com.unity.burst package version.");

            var report = new Report
            {
                unity = Application.unityVersion,
                burst = burstVersion,
                burstEnabled = burstEnabled,
                warmups = WarmupCount,
                cases = new[] { MeasureGrid(false), MeasureGrid(true), MeasureAkane() },
            };
            File.WriteAllText(Path.Combine(Application.dataPath, "..", "mesh-performance.json"),
                JsonUtility.ToJson(report, true));
        }

        private static Measurement MeasureGrid(bool withSeam)
        {
            var source = new Mesh();
            try
            {
                FillGrid(source, withSeam);
                return Measure(withSeam ? "grid-uv-seam" : "grid", source);
            }
            finally
            {
                Object.DestroyImmediate(source);
            }
        }

        private static Measurement MeasureAkane()
        {
            var assets = AssetDatabase.LoadAllAssetsAtPath(AkaneAssetPath);
            Assert.That(assets.OfType<Avatar>().Any(avatar => avatar.isValid && avatar.isHuman), Is.True,
                "Akane must import with a valid Humanoid Avatar.");
            var meshes = assets.OfType<Mesh>().OrderBy(mesh => mesh.name, StringComparer.Ordinal).ToArray();
            Assert.That(meshes, Has.Length.EqualTo(16));
            Assert.That(meshes.All(mesh => mesh.isReadable && CountTriangles(mesh) > 0), Is.True);
            return MeasureBatch(meshes);
        }

        private static Measurement MeasureBatch(Mesh[] sources)
        {
            var options = CreateOptions();
            var destinations = sources.Select(source => new Mesh()).ToArray();
            try
            {
                var inputCounts = sources.Select(CountTriangles).ToArray();
                var parameters = sources.Select((source, index) => (
                    source,
                    Target: CreateTarget(inputCounts[index]),
                    options,
                    destinations[index])).ToArray();
                var measurement = new Measurement
                {
                    name = "akane-all-meshes",
                    meshCount = sources.Length,
                    inputBlendShapes = sources.Sum(source => source.blendShapeCount),
                    inputBindPoses = sources.Sum(source => source.bindposes.Length),
                    inputTriangles = inputCounts.Sum(),
                    targetTriangles = parameters.Sum(parameter => (int)parameter.Target.Value),
                    milliseconds = new double[SampleCount],
                };
                int[] firstOutputCounts = null;
                RecordSamples(measurement,
                    clearDestinations: () =>
                    {
                        foreach (var destination in destinations)
                        {
                            destination.Clear();
                        }
                    },
                    simplify: () => MeshSimplifier.SimplifyBatch(parameters),
                    validateOutput: _ =>
                    {
                        var outputCounts = destinations.Select(CountTriangles).ToArray();
                        for (int meshIndex = 0; meshIndex < sources.Length; meshIndex++)
                        {
                            Assert.That(outputCounts[meshIndex], Is.InRange(1, inputCounts[meshIndex]), sources[meshIndex].name);
                        }
                        if (firstOutputCounts == null)
                        {
                            firstOutputCounts = outputCounts;
                            measurement.actualTriangles = outputCounts.Sum();
                            measurement.unchangedMeshCount = outputCounts.Where((count, index) => count == inputCounts[index]).Count();
                        }
                        Assert.That(outputCounts, Is.EqualTo(firstOutputCounts));
                    });
                Assert.That(measurement.actualTriangles, Is.LessThan(measurement.inputTriangles));
                RecordSurfaceError(measurement, sources, destinations);
                return measurement;
            }
            finally
            {
                foreach (var destination in destinations)
                {
                    Object.DestroyImmediate(destination);
                }
            }
        }

        private static Measurement Measure(string caseName, Mesh source)
        {
            var destination = new Mesh();
            try
            {
                int inputTriangles = CountTriangles(source);
                var target = CreateTarget(inputTriangles);
                var options = CreateOptions();
                var measurement = new Measurement
                {
                    name = caseName,
                    meshCount = 1,
                    inputBlendShapes = source.blendShapeCount,
                    inputBindPoses = source.bindposes.Length,
                    inputTriangles = inputTriangles,
                    targetTriangles = (int)target.Value,
                    milliseconds = new double[SampleCount],
                };
                RecordSamples(measurement,
                    clearDestinations: () => destination.Clear(),
                    simplify: () => MeshSimplifier.Simplify(source, target, options, destination),
                    validateOutput: isFirstIteration =>
                    {
                        int actualTriangles = CountTriangles(destination);
                        Assert.That(actualTriangles, Is.InRange(1, inputTriangles - 1));
                        if (isFirstIteration)
                        {
                            measurement.actualTriangles = actualTriangles;
                        }
                        Assert.That(actualTriangles, Is.EqualTo(measurement.actualTriangles));
                    });
                RecordSurfaceError(measurement, new[] { source }, new[] { destination });
                return measurement;
            }
            finally
            {
                Object.DestroyImmediate(destination);
            }
        }

        /// <summary>Times only simplification; output clearing and validation run outside the measured interval.</summary>
        private static void RecordSamples(Measurement measurement, Action clearDestinations, Action simplify,
            Action<bool> validateOutput)
        {
            for (int sampleIndex = -WarmupCount; sampleIndex < SampleCount; sampleIndex++)
            {
                clearDestinations();
                long start = Stopwatch.GetTimestamp();
                simplify();
                long elapsed = Stopwatch.GetTimestamp() - start;
                validateOutput(sampleIndex == -WarmupCount);
                if (sampleIndex >= 0)
                {
                    measurement.milliseconds[sampleIndex] = elapsed * 1000.0 / Stopwatch.Frequency;
                }
            }
        }

        private static void RecordSurfaceError(Measurement measurement, Mesh[] sources, Mesh[] destinations)
        {
            var error = MeshSurfaceErrorMeasurer.MeasureBatch(sources, destinations);
            measurement.surfaceRms = error.Rms;
            measurement.sampledSurfaceMax = error.SampledMax;
        }

        private static MeshSimplificationTarget CreateTarget(int inputTriangles)
        {
            return new MeshSimplificationTarget
            {
                Kind = MeshSimplificationTargetKind.AbsoluteTriangleCount,
                Value = Math.Max(1, inputTriangles / 4),
            };
        }

        private static MeshSimplifierOptions CreateOptions()
        {
            return new MeshSimplifierOptions
            {
                PreserveBorderEdges = false,
                StitchSeamEdges = true,
                BoneWeightDifferenceCost = 0.0005f,
                UseBarycentricCoordinateInterpolation = false,
                MinNormalDot = 0.2f,
            };
        }

        private static int CountTriangles(Mesh mesh)
        {
            int triangleCount = 0;
            for (int subMeshIndex = 0; subMeshIndex < mesh.subMeshCount; subMeshIndex++)
            {
                if (mesh.GetTopology(subMeshIndex) == MeshTopology.Triangles)
                {
                    triangleCount += (int)(mesh.GetIndexCount(subMeshIndex) / 3);
                }
            }
            return triangleCount;
        }

        private static void FillGrid(Mesh mesh, bool withSeam)
        {
            const int width = 96;
            int charts = withSeam ? 2 : 1;
            int columns = width / charts;
            int chartVertexCount = (columns + 1) * (width + 1);
            var vertices = new Vector3[chartVertexCount * charts];
            var uv = new Vector2[vertices.Length];
            var triangles = new int[width * width * 6];
            int index = 0;
            for (int chart = 0; chart < charts; chart++)
            {
                for (int z = 0; z <= width; z++)
                {
                    for (int x = 0; x <= columns; x++)
                    {
                        int vertex = chart * chartVertexCount + z * (columns + 1) + x;
                        int globalX = chart * columns + x;
                        vertices[vertex] = new Vector3(globalX, ((globalX * 13 + z * 17) % 19) * 0.025f, z);
                        uv[vertex] = new Vector2((float)x / columns, (float)z / width);
                        if (z < width && x < columns)
                        {
                            int nextRow = vertex + columns + 1;
                            triangles[index++] = vertex;
                            triangles[index++] = nextRow;
                            triangles[index++] = vertex + 1;
                            triangles[index++] = vertex + 1;
                            triangles[index++] = nextRow;
                            triangles[index++] = nextRow + 1;
                        }
                    }
                }
            }
            mesh.vertices = vertices;
            mesh.uv = uv;
            mesh.triangles = triangles;
        }
    }
}
