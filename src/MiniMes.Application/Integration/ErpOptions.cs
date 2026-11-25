namespace MiniMes.Application.Integration;

// Spec M8: the ERP interface settings ("Erp" section). Off by default: M8 is optional (P2), and with it off the
// MES never writes an outbox row nor connects to RabbitMQ, so everything built before M8 runs unchanged.
public sealed class ErpOptions
{
    public const string SectionName = "Erp";

    public bool Enabled { get; set; }

    // Rule I13: failed tries before a message goes to Failed and waits for a person.
    public int MaxAttempts { get; set; } = 10;

    // Rule I13: a Pending message older than this turns the monitor's health bar orange.
    public int PendingAlertMinutes { get; set; } = 15;

    public int DispatchIntervalSeconds { get; set; } = 2;

    public RabbitMqOptions RabbitMq { get; set; } = new();
}

// The password is a secret: user-secrets in Development (Erp:RabbitMq:Password), an environment variable elsewhere.
public sealed class RabbitMqOptions
{
    public string Host { get; set; } = "localhost";
    public int Port { get; set; } = 5672;
    public string VirtualHost { get; set; } = "/";
    public string UserName { get; set; } = "minimes";
    public string Password { get; set; } = "";
}
