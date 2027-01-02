using Unity.Mathematics;

namespace Meshia.MeshSimplification
{
    /// <summary>
    /// One scalar attribute's least-squares error: position error plus
    /// Weight * (attribute - dot(MeanPrediction, homogeneousPosition))².
    /// </summary>
    struct AppearanceQuadric
    {
        internal float Weight;
        internal float4 MeanPrediction;
        internal ErrorQuadric PositionError;

        // Combine centered moments rather than subtracting two nearly equal
        // second moments when eliminating the attribute (the Schur complement).
        public static AppearanceQuadric operator +(AppearanceQuadric left, AppearanceQuadric right)
        {
            if (left.Weight == 0f)
            {
                return right;
            }
            if (right.Weight == 0f)
            {
                return left;
            }

            float total = left.Weight + right.Weight;
            float fraction = right.Weight / total;
            float4 difference = right.MeanPrediction - left.MeanPrediction;
            return new AppearanceQuadric
            {
                Weight = total,
                MeanPrediction = left.MeanPrediction + fraction * difference,
                PositionError = left.PositionError + right.PositionError +
                    new ErrorQuadric(difference, left.Weight * fraction),
            };
        }

        internal readonly float Predict(float3 position) => math.dot(MeanPrediction, new float4(position, 1f));
    }
}
