namespace Orbit.Domain.Interfaces;

/// <summary>The temporary email domains that get no new account.</summary>
public interface IDisposableEmailDomains
{
    /// <summary>Whether the domain of <paramref name="emailAddress"/>, or a parent of it, is on the list.</summary>
    bool Contains(string emailAddress);
}
