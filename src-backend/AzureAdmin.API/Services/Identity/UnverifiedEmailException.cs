namespace AzureAdmin.API.Services.Identity;

/// <summary>
/// A Keycloak login matches an existing local user by e-mail, but Keycloak has not verified that e-mail.
/// </summary>
public sealed class UnverifiedEmailException()
    : Exception("An account with this e-mail already exists, and the e-mail is not verified in Keycloak. "
        + "Ask an administrator to verify it, then sign in again.");
