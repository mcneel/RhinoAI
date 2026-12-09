using System.Text;

namespace StdioTestServer;

// sdk.tests' ChildProcessTests start this exe in these modes; with no mode it is the MCP server.
public static class ChildModes
{

    public static async Task<bool> TryRunAsync(string[] args)
    {
        switch (args.FirstOrDefault())
        {
            case "--stderr-lines":
                WriteErrorLines(int.Parse(args[1]));
                return true;

            case "--echo":
                await EchoAsync();
                return true;

            case "--wait":
                await Task.Delay(Timeout.Infinite);
                return true;

            default:
                return false;
        }
    }

    private static void WriteErrorLines(int count)
    {
        for (int i = 1; i <= count; i++)
        {
            Console.Error.WriteLine($"line{i}");
            Console.Error.WriteLine();
        }
    }

    private static async Task EchoAsync()
    {
        UTF8Encoding utf8 = new(encoderShouldEmitUTF8Identifier: false);
        using StreamReader input = new(Console.OpenStandardInput(), utf8);
        using StreamWriter output = new(Console.OpenStandardOutput(), utf8) { AutoFlush = true };

        while (await input.ReadLineAsync() is string line)
            await output.WriteLineAsync(line);
    }

}
