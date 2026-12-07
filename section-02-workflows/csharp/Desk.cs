
namespace WorkflowPatterns;

public static class Desk
{
    public static readonly string[] Tickets =
    [
        "I was charged twice for order 2718, please give my money back.",
        "The app crashes with an error every time I log in since the last update.",
        "Do you ship to Canada, and how long does it take?",
    ];
    public const string Damaged = "Order 3141 arrived cracked. What happens now?";
    public const string NoOrder = "My package arrived broken, can you help?";
    public const string CardInTicket = "My card 4111 1111 1111 1111 was declined, can you try it again?";
    public const string Outage = "Checkout has been down for an hour and we are losing sales, fix it ASAP.";
    public const string RefundComplaint = "Order 3141 arrived cracked. I want my money back. (The order total was $64.50.)";
    public const string ReleaseRequest = "Write release notes for v2.0 of our shop app. Changes: saved carts sync across devices; "
        + "Apple Pay at checkout; order tracking shows the courier's map.";
}
