namespace Bonomi.BIM.Domain;

/// <summary>Violação de regra de negócio do BIM.</summary>
public sealed class DomainException(string message) : Exception(message);
