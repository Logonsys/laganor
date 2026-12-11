using System.Text;

namespace Laganor.Cli;

internal interface IPassphraseReader
{
    string Read(string prompt);
}

internal sealed class ConsolePassphraseReader : IPassphraseReader
{
    private readonly TextWriter _prompt;

    public ConsolePassphraseReader(TextWriter prompt)
    {
        _prompt = prompt;
    }

    public string Read(string prompt)
    {
        if (Console.IsInputRedirected)
        {
            return Console.In.ReadLine() ?? "";
        }

        _prompt.Write(prompt);
        var entered = new StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter)
            {
                break;
            }

            if (key.Key == ConsoleKey.Backspace)
            {
                if (entered.Length > 0)
                {
                    entered.Length--;
                }

                continue;
            }

            if (!char.IsControl(key.KeyChar))
            {
                entered.Append(key.KeyChar);
            }
        }

        _prompt.WriteLine();
        var passphrase = entered.ToString();
        entered.Clear();
        return passphrase;
    }
}
