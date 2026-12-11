namespace Bonomi.BIM.Domain.Alerts;

/// <summary>
/// Último nível conhecido de um alerta (regra + recurso). Persistido para não notificar de novo depois de reiniciar (RF133)
/// e para guardar a janela de amostras das regras que não vêm de métricas do heartbeat.
/// </summary>
public sealed class AlertState
{
    public const int MaxSamples = 60;

    private AlertState() { }

    public Guid Id { get; private set; }
    public string RuleKey { get; private set; } = "";
    public string Resource { get; private set; } = "";
    public string RootResource { get; private set; } = "";
    public string RootName { get; private set; } = "";
    public AlertLevel Level { get; private set; }
    public string Message { get; private set; } = "";
    public List<double> Samples { get; private set; } = new();
    public DateTimeOffset Since { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    public static AlertState Create(AlertKey key, string rootResource, string rootName, DateTimeOffset now) => new()
    {
        Id = Guid.CreateVersion7(now), RuleKey = key.RuleKey, Resource = key.Resource, RootResource = rootResource, RootName = rootName,
        Level = AlertLevel.Normal, Since = now, UpdatedAt = now,
    };

    public AlertKey Key => new(RuleKey, Resource);

    public void AddSample(double value)
    {
        Samples.Add(value);
        if (Samples.Count > MaxSamples) Samples.RemoveRange(0, Samples.Count - MaxSamples);
    }

    /// <summary>Devolve a transição (RF133: igual ao anterior = None).</summary>
    public AlertTransition Apply(AlertLevel level, string message, string rootName, DateTimeOffset now)
    {
        var previous = Level;
        Message = message; RootName = rootName; UpdatedAt = now;
        if (level == previous) return AlertTransition.None;
        Level = level; Since = now;
        return (previous, level) switch
        {
            (AlertLevel.Normal, _) => AlertTransition.Raised,
            (_, AlertLevel.Normal) => AlertTransition.Resolved,
            _ when level > previous => AlertTransition.Escalated,
            _ => AlertTransition.Deescalated
        };
    }
}

public enum NotificationChannelKind { Email, Telegram, Webhook, WhatsApp }

public enum NotificationEvent { Opened, Escalated, Resolved, Test, NewAlert }

public enum DeliveryStatus { Pending, Sent, Failed }

/// <summary>Canal de notificação (RF128, RF130, RF131). Segredo guardado cifrado (SDD §17.4).</summary>
public sealed class NotificationChannel
{
    private NotificationChannel() { }

    public NotificationChannelKind Kind { get; private set; }
    public bool Enabled { get; private set; }
    public Dictionary<string, string> Settings { get; private set; } = new();
    public string? ProtectedSecret { get; private set; }
    public DateTimeOffset? LastSentAt { get; private set; }
    public string? LastError { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    private static readonly Dictionary<NotificationChannelKind, string[]> Required = new()
    {
        [NotificationChannelKind.Email] = ["host", "port", "from", "to"],
        [NotificationChannelKind.Telegram] = ["chatId"],
        [NotificationChannelKind.Webhook] = ["url"],
        [NotificationChannelKind.WhatsApp] = ["baseUrl", "instance", "to"],
    };

    private static readonly Dictionary<NotificationChannelKind, string[]> Allowed = new()
    {
        [NotificationChannelKind.Email] = ["host", "port", "useTls", "user", "from", "to"],
        [NotificationChannelKind.Telegram] = ["chatId", "apiBaseUrl"],
        [NotificationChannelKind.Webhook] = ["url"],
        [NotificationChannelKind.WhatsApp] = ["baseUrl", "instance", "to"],
    };

    private static readonly System.Text.RegularExpressions.Regex WhatsAppRecipient = new(@"^(\d{10,15}|[0-9-]{5,40}@g\.us)$");

    /// <summary>Destinos do canal WhatsApp (D39): números com DDI ou grupos, separados por vírgula ou ponto e vírgula.</summary>
    public static IReadOnlyList<string> WhatsAppRecipients(string to)
        => to.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>D40: HTTPS, ou HTTP só para localhost, IP privado ou nome sem ponto (serviço do Docker).</summary>
    public static bool IsAllowedEvolutionUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return false;
        if (u.Scheme == Uri.UriSchemeHttps) return true;
        if (u.Scheme != Uri.UriSchemeHttp) return false;
        if (u.IsLoopback || !u.Host.Contains('.')) return true;
        if (!System.Net.IPAddress.TryParse(u.Host, out var ip) || ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) return false;
        var b = ip.GetAddressBytes();
        return b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168);
    }

    public static NotificationChannel Create(NotificationChannelKind kind, DateTimeOffset now) => new() { Kind = kind, UpdatedAt = now };

    /// <param name="protectedSecret">null mantém o segredo atual.</param>
    public void Configure(bool enabled, IReadOnlyDictionary<string, string> settings, string? protectedSecret, DateTimeOffset now)
    {
        var clean = settings.Where(kv => Allowed[Kind].Contains(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
            .ToDictionary(kv => kv.Key, kv => kv.Value.Trim());
        if (enabled)
        {
            var missing = Required[Kind].Where(k => !clean.ContainsKey(k)).ToList();
            if (missing.Count > 0) throw new DomainException($"Campos obrigatórios: {string.Join(", ", missing)}.");
            if (Kind == NotificationChannelKind.Webhook && !(Uri.TryCreate(clean["url"], UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps
                || clean["url"].StartsWith("http://localhost", StringComparison.OrdinalIgnoreCase) || clean["url"].StartsWith("http://127.0.0.1", StringComparison.Ordinal)))
                throw new DomainException("O webhook precisa de URL HTTPS.");
            if (Kind == NotificationChannelKind.Email && (!int.TryParse(clean["port"], out var port) || port is < 1 or > 65535))
                throw new DomainException("Porta SMTP inválida.");
            if (Kind == NotificationChannelKind.Telegram && (protectedSecret ?? ProtectedSecret) is null)
                throw new DomainException("Informe o token do bot.");
            if (Kind == NotificationChannelKind.WhatsApp)
            {
                if (!IsAllowedEvolutionUrl(clean["baseUrl"]))
                    throw new DomainException("A Evolution API precisa de URL HTTPS (HTTP só para endereço interno: localhost, IP privado ou serviço do Docker).");
                var to = WhatsAppRecipients(clean["to"]);
                if (to.Count == 0 || to.Any(n => !WhatsAppRecipient.IsMatch(n)))
                    throw new DomainException("Cada destino é um número com DDI, só dígitos (ex.: 5511999998888), ou um grupo terminado em @g.us.");
                if ((protectedSecret ?? ProtectedSecret) is null) throw new DomainException("Informe a chave (apikey) da Evolution API.");
            }
        }
        Enabled = enabled; Settings = clean; UpdatedAt = now;
        if (protectedSecret is not null) ProtectedSecret = protectedSecret.Length == 0 ? null : protectedSecret;
    }

    public void RecordResult(bool ok, string? error, DateTimeOffset now)
    {
        if (ok) { LastSentAt = now; LastError = null; } else LastError = error;
    }
}

/// <summary>Caixa de saída (D14): até 5 tentativas com espera crescente.</summary>
public sealed class NotificationDelivery
{
    public const int MaxAttempts = 5;

    private NotificationDelivery() { }

    public Guid Id { get; private set; }
    public Guid? IncidentId { get; private set; }
    public NotificationChannelKind Channel { get; private set; }
    public NotificationEvent Event { get; private set; }
    public string Subject { get; private set; } = "";
    public string Body { get; private set; } = "";
    /// <summary>JSON para o webhook.</summary>
    public string Payload { get; private set; } = "";
    public DeliveryStatus Status { get; private set; }
    public int Attempts { get; private set; }
    public DateTimeOffset NextAttemptAt { get; private set; }
    public string? LastError { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset? SentAt { get; private set; }

    public static NotificationDelivery Create(Guid? incidentId, NotificationChannelKind channel, NotificationEvent ev, string subject, string body,
        string payload, DateTimeOffset now) => new()
    {
        Id = Guid.CreateVersion7(now), IncidentId = incidentId, Channel = channel, Event = ev, Subject = subject, Body = body, Payload = payload,
        Status = DeliveryStatus.Pending, NextAttemptAt = now, CreatedAt = now,
    };

    public void Succeeded(DateTimeOffset now)
    {
        Attempts++; Status = DeliveryStatus.Sent; SentAt = now; LastError = null;
    }

    public void Failed(string error, DateTimeOffset now)
    {
        Attempts++; LastError = error.Length > 1000 ? error[..1000] : error;
        if (Attempts >= MaxAttempts) Status = DeliveryStatus.Failed;
        else NextAttemptAt = now + TimeSpan.FromSeconds(15 * Math.Pow(2, Attempts - 1)); // 15 s, 30 s, 1 min, 2 min
    }
}
