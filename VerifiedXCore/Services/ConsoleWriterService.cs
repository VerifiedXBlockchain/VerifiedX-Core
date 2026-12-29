using Spectre.Console;

namespace VerifiedXCore.Services
{
    public class ConsoleWriterService
    {
        /// <summary>
        /// Runs what is only for the look of the screen. Without a console (a service, or output that is redirected) Windows
        /// refuses to clear it, to move its cursor and to say how wide it is, and none of that may end the work that shows it.
        /// </summary>
        private static void OnScreen(Action draw)
        {
            try { draw(); }
            catch (Exception) { }
        }

        /// <summary>Empties the console, where there is one.</summary>
        public static void Clear() => OnScreen(Console.Clear);

        /// <summary>The next line goes to the top of the console, where there is one.</summary>
        public static void ToTop() => OnScreen(() => Console.SetCursorPosition(0, 0));

        /// <summary>Dashes as wide as the console, or as wide as most are.</summary>
        private static string Dashes()
        {
            var width = 80;
            OnScreen(() => width = Console.WindowWidth);
            return new string('-', Math.Max(1, width - 1));
        }

        public static void Output(string text)
        {
            if(Globals.StopConsoleOutput != true)
            {
                Console.WriteLine(text);
            }
        }

        public static void OutputSameLine(string text)
        {
            if (Globals.StopConsoleOutput != true)
            {
                Console.Write($"\r{text}");
            }
        }

        public static void OutputMarked(string text)
        {
            if (Globals.StopConsoleOutput != true)
            {
                AnsiConsole.MarkupLine($"{text}");
            }
        }

        public static void OutputSameLineMarked(string text)
        {
            if (Globals.StopConsoleOutput != true)
            {
                AnsiConsole.Markup($"\r{text}");
            }
        }

        public static void OutputVal(string text)
        {
            if (Globals.StopValConsoleOutput != true)
            {
                Console.WriteLine(Dashes());
                Console.WriteLine(text);
            }
        }

        /// <summary>Validator console lines for caster/consensus diagnostics. Gated by <see cref="Globals.CasterLogEnabled"/> (not <see cref="Globals.StopValConsoleOutput"/>).</summary>
        public static void OutputValCaster(string text)
        {
            if (!Globals.CasterLogEnabled || Globals.StopConsoleOutput)
                return;

            Console.WriteLine(Dashes());
            Console.WriteLine(text);
        }

        public static void OutputValSameLine(string text)
        {
            if (Globals.StopValConsoleOutput != true)
            {
                Console.Write($"\r{text}");
            }
        }

        public static void OutputValMarked(string text)
        {
            if (Globals.StopValConsoleOutput != true)
            {
                AnsiConsole.MarkupLine($"{text}");
            }
        }

        public static void OutputValSameLineMarked(string text)
        {
            if (Globals.StopValConsoleOutput != true)
            {
                AnsiConsole.Markup($"\r{text}");
            }
        }
    }
}
