
namespace LadleLoom;

public sealed record Payment(string IdempotencyKey, int OrderId, double Amount, bool Signed);

public sealed class StandInProvider
{
    readonly List<Payment> calls = [];
    readonly Lock gate = new();

    public static readonly string[] Answers = ["pays", "declines", "silent"];
    public string Answer { get; set; } = "pays";

    public void Refund(int orderId, double amount, string idempotencyKey, string apiKey)
    {
        if (Answer == "declines") throw new Declined("the provider declined it");
        lock (gate)
        {
            if (calls.All(c => c.IdempotencyKey != idempotencyKey))
                calls.Add(new Payment(idempotencyKey, orderId, amount, apiKey.Length > 0));
        }
        if (Answer == "silent") throw new HttpRequestException("no answer from the payment provider");
    }

    public bool Paid(string idempotencyKey, string apiKey)
    {
        lock (gate) return calls.Any(c => c.IdempotencyKey == idempotencyKey);
    }

    public List<Payment> Calls
    {
        get { lock (gate) return [.. calls]; }
    }

    public void Clear()
    {
        lock (gate) calls.Clear();
    }
}

public sealed class Declined(string message) : Exception(message);

public static class Payments
{
    public static readonly StandInProvider Provider = new();

    public static void PayRefund(int orderId, double amount, string idempotencyKey) =>
        Provider.Refund(orderId, amount, idempotencyKey, Environment.GetEnvironmentVariable("DESK_REFUND_KEY") ?? "");

    public static bool RefundPaid(string idempotencyKey) =>
        Provider.Paid(idempotencyKey, Environment.GetEnvironmentVariable("DESK_REFUND_KEY") ?? "");
}
