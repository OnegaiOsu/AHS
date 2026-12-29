using System.Text;
using HSAssist.Core.Updates;
using HSAssist.Sign;

// Typed blind; from a pipe it is one line.
static string? Password(string question)
{
    Console.Write(question + ": ");
    if (Console.IsInputRedirected) return Console.ReadLine();
    var typed = new StringBuilder();
    try
    {
        while (Console.ReadKey(intercept: true) is { Key: not ConsoleKey.Enter } key)
            if (key.Key == ConsoleKey.Escape) typed.Clear();
            else if (key.Key == ConsoleKey.Backspace) { if (typed.Length > 0) typed.Length--; }
            else if (!char.IsControl(key.KeyChar)) typed.Append(key.KeyChar);
    }
    catch (InvalidOperationException) { return null; }          // no window to type in
    Console.WriteLine();
    return typed.ToString();
}

string? list = SignTool.RepositoryOf(AppContext.BaseDirectory) is { } root ? Path.Combine(root, "src", "HSAssist.Core", "Updates", "UpdateKeys.cs") : null;
return new SignTool(Password, Console.WriteLine, UpdateKeys.Accepted, list).Run(args);
