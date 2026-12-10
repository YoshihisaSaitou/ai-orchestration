using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using AiOrchestration.Contracts.Runs;

namespace AiOrchestration.Application.Runs;

public sealed partial class DeterministicVerifierExecutor
{
    public const string VerifierVersion = "deterministic-verifier-v1";

    public WorkerVerifierResultRequestV1 Execute(
        string workerId,
        WorkerVerifierContextResponseV1 context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var claim = Verify(context.CandidateText);
        return new WorkerVerifierResultRequestV1(
            workerId,
            context.RunId,
            context.RunVersion,
            context.AnswerCandidateId,
            context.AnswerCandidateOutputHash,
            "verification-result-v1",
            VerifierVersion,
            [claim]);
    }

    internal static WorkerVerificationClaimV1 Verify(string candidateText)
    {
        ArgumentNullException.ThrowIfNull(candidateText);
        var trimmed = candidateText.Trim();
        var match = ArithmeticExpression().Match(trimmed);
        if (match.Success)
        {
            return VerifyArithmetic(candidateText, match);
        }

        if (trimmed.StartsWith('{') || trimmed.StartsWith('['))
        {
            try
            {
                using var _ = JsonDocument.Parse(trimmed);
                return new WorkerVerificationClaimV1(
                    "candidate",
                    candidateText,
                    "json",
                    "json-syntax-v1",
                    "verified",
                    "valid_json");
            }
            catch (JsonException)
            {
                return new WorkerVerificationClaimV1(
                    "candidate",
                    candidateText,
                    "json",
                    "json-syntax-v1",
                    "contradicted",
                    "invalid_json");
            }
        }

        return new WorkerVerificationClaimV1(
            "candidate",
            candidateText,
            "text",
            "unsupported-v1",
            "not_run",
            null);
    }

    private static WorkerVerificationClaimV1 VerifyArithmetic(string candidateText, Match match)
    {
        try
        {
            var left = decimal.Parse(match.Groups["left"].Value, NumberStyles.Number, CultureInfo.InvariantCulture);
            var right = decimal.Parse(match.Groups["right"].Value, NumberStyles.Number, CultureInfo.InvariantCulture);
            var expected = decimal.Parse(match.Groups["expected"].Value, NumberStyles.Number, CultureInfo.InvariantCulture);
            var actual = match.Groups["operator"].Value switch
            {
                "+" => left + right,
                "-" => left - right,
                "*" => left * right,
                "/" when right != 0 => left / right,
                "/" => throw new DivideByZeroException(),
                _ => throw new InvalidOperationException("Unsupported arithmetic operator."),
            };
            return new WorkerVerificationClaimV1(
                "candidate",
                candidateText,
                "arithmetic",
                "decimal-arithmetic-v1",
                actual == expected ? "verified" : "contradicted",
                actual.ToString(CultureInfo.InvariantCulture));
        }
        catch (Exception exception) when (exception is ArithmeticException or FormatException)
        {
            return new WorkerVerificationClaimV1(
                "candidate",
                candidateText,
                "arithmetic",
                "decimal-arithmetic-v1",
                "error",
                "arithmetic_error");
        }
    }

    [GeneratedRegex(@"^\s*(?<left>[+-]?(?:\d+(?:\.\d+)?|\.\d+))\s*(?<operator>[+\-*/])\s*(?<right>[+-]?(?:\d+(?:\.\d+)?|\.\d+))\s*=\s*(?<expected>[+-]?(?:\d+(?:\.\d+)?|\.\d+))\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex ArithmeticExpression();
}
