namespace PullPing;

/// <summary>Tokens and other secrets, by name. The Mac's keychain; on Windows files that only this Windows user can unwrap.</summary>
internal interface ISecretStore
{
    /// <summary>"" when there is none. Throws when there is one that cannot be read: that is no reason to write a new one over it.</summary>
    string Get(string name);
    /// <summary>An empty value deletes it. False when it could not be stored.</summary>
    bool Set(string name, string value);
}

internal interface ISecretWrap
{
    string Protect(string plain);
    string Unprotect(string stored);
}
