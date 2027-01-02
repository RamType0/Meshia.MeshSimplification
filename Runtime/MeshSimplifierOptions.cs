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
        /// If you find that the texture is distorted, try toggling this option.
        /// </summary>
        [Tooltip("If you find that the texture is distorted, try toggling this option.")]
        public bool UseBarycentricCoordinateInterpolation;
        /// <summary>Squared UV error multiplier per component, in geometry cost units. Zero disables it.</summary>
        [Min(0)]
        public float UVQuadricWeight;
        /// <summary>Squared vertex color error multiplier per component, in geometry cost units. Zero disables it.</summary>
        [Min(0)]
        public float ColorQuadricWeight;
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
                   MinNormalDot == other.MinNormalDot;
        }

        public readonly override int GetHashCode()
        {
            return HashCode.Combine(PreserveBorderEdges, MinNormalDot, BoneWeightDifferenceCost, StitchSeamEdges,
                UseBarycentricCoordinateInterpolation, UVQuadricWeight, ColorQuadricWeight);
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
