#nullable enable
using System;
using UnityEngine;
using Unity.Collections;
using Unity.Mathematics;
using Unity.Collections.LowLevel.Unsafe;
using System.Runtime.CompilerServices;
namespace Meshia.MeshSimplification
{
    [Serializable]
    public struct MeshSimplifierOptions : IEquatable<MeshSimplifierOptions>
    {
        public static MeshSimplifierOptions Default => new()
        {
            PreserveBorderEdges = false,
            StitchSeamEdges = true,
            BoneWeightDifferenceCost = 0.0005f,
            UseBarycentricCoordinateInterpolation = false,
            MinNormalDot = 0.2f,
        };

        /// <summary>
        /// If you want to suppress hole generation during simplification, enable this option.
        /// </summary>
        [Tooltip("If you want to suppress hole generation during simplification, enable this option.")]
        public bool PreserveBorderEdges;
        /// <summary>
        /// Simplifies matching seam edges as shared geometry while keeping chart
        /// attributes such as UVs in separate output vertices.
        /// </summary>
        public bool StitchSeamEdges;
        /// <summary>
        /// Add this coefficient times the squared bone-weight distance to the merge cost.
        /// Use zero to disable. The coefficient is in merge-cost units.
        /// </summary>
        [Min(0)]
        public float BoneWeightDifferenceCost;
        /// <summary>
        /// Use barycentric interpolation for directions and blend shape deltas where available; UVs and colors always use appearance fitting.
        /// </summary>
        [Tooltip("Use barycentric interpolation for directions and blend shape deltas where available; UVs and colors always use appearance fitting.")]
        public bool UseBarycentricCoordinateInterpolation;
        /// <summary>Squared UV0 error multiplier per component, in geometry cost units. Zero disables the cost, not attribute reconstruction.</summary>
        [Min(0)]
        public float UV0QuadricWeight;
        /// <summary>Squared UV1 error multiplier per component, in geometry cost units. Zero disables the cost, not attribute reconstruction.</summary>
        [Min(0)]
        public float UV1QuadricWeight;
        /// <summary>Squared UV2 error multiplier per component, in geometry cost units. Zero disables the cost, not attribute reconstruction.</summary>
        [Min(0)]
        public float UV2QuadricWeight;
        /// <summary>Squared UV3 error multiplier per component, in geometry cost units. Zero disables the cost, not attribute reconstruction.</summary>
        [Min(0)]
        public float UV3QuadricWeight;
        /// <summary>Squared UV4 error multiplier per component, in geometry cost units. Zero disables the cost, not attribute reconstruction.</summary>
        [Min(0)]
        public float UV4QuadricWeight;
        /// <summary>Squared UV5 error multiplier per component, in geometry cost units. Zero disables the cost, not attribute reconstruction.</summary>
        [Min(0)]
        public float UV5QuadricWeight;
        /// <summary>Squared UV6 error multiplier per component, in geometry cost units. Zero disables the cost, not attribute reconstruction.</summary>
        [Min(0)]
        public float UV6QuadricWeight;
        /// <summary>Squared UV7 error multiplier per component, in geometry cost units. Zero disables the cost, not attribute reconstruction.</summary>
        [Min(0)]
        public float UV7QuadricWeight;
        /// <summary>Squared vertex color error multiplier per component, in geometry cost units. Zero disables the cost, not attribute reconstruction.</summary>
        [Min(0)]
        public float ColorQuadricWeight;
        /// <summary>Scale UV, vertex color, and bone weight costs by the squared input mesh diagonal.</summary>
        public bool ScaleAttributeCostsByMeshBounds;
        [Range(-1, 1)]
        public float MinNormalDot;
        public readonly override bool Equals(object obj)
        {
            return obj is MeshSimplifierOptions options && Equals(options);
        }

        public readonly bool Equals(MeshSimplifierOptions other)
        {
            return PreserveBorderEdges == other.PreserveBorderEdges &&
                   StitchSeamEdges == other.StitchSeamEdges &&
                   BoneWeightDifferenceCost.Equals(other.BoneWeightDifferenceCost) &&
                   UseBarycentricCoordinateInterpolation == other.UseBarycentricCoordinateInterpolation &&
                   UV0QuadricWeight.Equals(other.UV0QuadricWeight) &&
                   UV1QuadricWeight.Equals(other.UV1QuadricWeight) &&
                   UV2QuadricWeight.Equals(other.UV2QuadricWeight) &&
                   UV3QuadricWeight.Equals(other.UV3QuadricWeight) &&
                   UV4QuadricWeight.Equals(other.UV4QuadricWeight) &&
                   UV5QuadricWeight.Equals(other.UV5QuadricWeight) &&
                   UV6QuadricWeight.Equals(other.UV6QuadricWeight) &&
                   UV7QuadricWeight.Equals(other.UV7QuadricWeight) &&
                   ColorQuadricWeight.Equals(other.ColorQuadricWeight) &&
                   ScaleAttributeCostsByMeshBounds == other.ScaleAttributeCostsByMeshBounds &&
                   MinNormalDot.Equals(other.MinNormalDot);
        }

        public readonly override int GetHashCode()
        {
            return HashCode.Combine(PreserveBorderEdges, MinNormalDot, BoneWeightDifferenceCost, StitchSeamEdges,
                UseBarycentricCoordinateInterpolation, ColorQuadricWeight, ScaleAttributeCostsByMeshBounds,
                HashCode.Combine(UV0QuadricWeight, UV1QuadricWeight, UV2QuadricWeight, UV3QuadricWeight,
                    UV4QuadricWeight, UV5QuadricWeight, UV6QuadricWeight, UV7QuadricWeight));
        }

        public static bool operator ==(MeshSimplifierOptions left, MeshSimplifierOptions right)
        {
            return left.Equals(right);
        }

        public static bool operator !=(MeshSimplifierOptions left, MeshSimplifierOptions right)
        {
            return !(left == right);
        }
    }
}
