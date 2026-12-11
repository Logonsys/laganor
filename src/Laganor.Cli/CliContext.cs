using System.Collections;
using Laganor.Core.Platform;

namespace Laganor.Cli;

internal sealed record CliContext(TextWriter Out, TextWriter Error, Text Text, IPassphraseReader Passphrases, IDictionary Environment)
{
    public IUserCredentialStore? Credentials { get; init; }

    public TextReader? Input { get; init; }

    public HttpMessageHandler? Handler { get; init; }

    public IServiceProvider? Platform { get; init; }
}
