
using System.Text.RegularExpressions;

namespace LlmGateway;

public sealed record TierModel(double[] Weights, double Bias)
{
    public double PHard(string text)
    {
        double z = Bias;
        double[] x = TierClassifier.Features(text);
        for (int j = 0; j < Weights.Length; j++) z += Weights[j] * x[j];
        return TierClassifier.Sigmoid(z);
    }
}

public sealed record LeaveOneOut(int Right, List<int> Wrong, List<int> Unsure, List<double> PHard);

public static partial class TierClassifier
{
    public static readonly string[] FeatureNames = ["words", "order numbers", "questions", "joins", "reasoning words", "names a policy"];

    static readonly HashSet<string> Reasoning = ["explain", "why", "whether", "compare", "work", "design", "trade", "offs", "should",
                                                 "calculate", "total", "split", "exception"];
    static readonly HashSet<string> Policy = ["policy", "rule", "chargeback", "faulty", "partial", "credit", "tax", "exception", "discount"];
    static readonly HashSet<string> Joins = ["and", "also", "then", "but"];

    public const double LearningRate = 0.5;
    public const int Epochs = 400;
    public const double Floor = 0.6;

    public static double[] Features(string text)
    {
        string clean = Telemetry.Redact(text).ToLowerInvariant();
        List<string> words = Word().Matches(clean).Select(m => m.Value).ToList();
        return
        [
            words.Count / 20.0,
            OrderNumber().Matches(clean).Count / 2.0,
            clean.Count(c => c == '?') / 2.0,
            words.Count(Joins.Contains) / 2.0,
            words.Count(Reasoning.Contains) / 2.0,
            words.Any(Policy.Contains) ? 1.0 : 0.0,
        ];
    }

    public static double Sigmoid(double z) => 1.0 / (1.0 + Math.Exp(-z));

    public static TierModel Train(IReadOnlyList<string> texts, IReadOnlyList<string> tiers)
    {
        List<double[]> xs = texts.Select(Features).ToList();
        List<double> ys = tiers.Select(t => t == "hard" ? 1.0 : 0.0).ToList();
        int k = FeatureNames.Length, n = xs.Count;
        var weights = new double[k];
        double bias = 0.0;
        for (int epoch = 0; epoch < Epochs; epoch++)
        {
            var gradW = new double[k];
            double gradB = 0.0;
            for (int i = 0; i < n; i++)
            {
                double z = bias;
                for (int j = 0; j < k; j++) z += weights[j] * xs[i][j];
                double error = Sigmoid(z) - ys[i];
                for (int j = 0; j < k; j++) gradW[j] += error * xs[i][j];
                gradB += error;
            }

            for (int j = 0; j < k; j++) weights[j] -= LearningRate * gradW[j] / n;
            bias -= LearningRate * gradB / n;
        }

        return new TierModel(weights, bias);
    }

    public static string Decide(double pHard, double floor = Floor)
    {
        double confidence = Math.Max(pHard, 1.0 - pHard);
        if (confidence < floor) return "unsure";
        return pHard >= 0.5 ? "hard" : "simple";
    }

    public static LeaveOneOut LeaveOneOut(IReadOnlyList<string> texts, IReadOnlyList<string> tiers, double floor = Floor)
    {
        int right = 0;
        List<int> wrong = [], unsure = [];
        List<double> probabilities = [];
        for (int i = 0; i < texts.Count; i++)
        {
            TierModel model = Train(texts.Where((_, j) => j != i).ToList(), tiers.Where((_, j) => j != i).ToList());
            double p = model.PHard(texts[i]);
            probabilities.Add(p);
            string verdict = Decide(p, floor);
            if (verdict == "unsure") unsure.Add(i);
            else if (verdict == tiers[i]) right++;
            else wrong.Add(i);
        }

        return new LeaveOneOut(right, wrong, unsure, probabilities);
    }

    [GeneratedRegex("[a-z0-9]+")]
    private static partial Regex Word();

    [GeneratedRegex(@"\b\d{4}\b")]
    private static partial Regex OrderNumber();
}
