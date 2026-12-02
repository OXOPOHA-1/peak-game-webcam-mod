using System;

namespace PeakWebcam
{
    public enum UiLanguage { Auto, English, Russian, Ukrainian }

    // Menu language. Every text a player can read is written at its call site in all three
    // languages, so a missing translation cannot exist and the source stays searchable:
    //     L.T("Камера выключена", "Camera is off", "Камеру вимкнено")
    // The language is local to each player and never travels over the network.
    public static class L
    {
        public const int Ru = 0, En = 1, Uk = 2;
        // Russian until the plugin resolves the real language at startup (unit tests rely on it).
        public static int Current { get; private set; } = Ru;
        // Bumps on every change; holders of cached text compare it and rebuild.
        public static int Version { get; private set; }

        public static string T(string ru, string en, string uk) => Current == En ? en : Current == Uk ? uk : ru;
        public static string[] A(string[] ru, string[] en, string[] uk) => Current == En ? en : Current == Uk ? uk : ru;

        // The word form for a count. Russian and Ukrainian share the one/few/many rule
        // (1 камера, 2 камеры, 5 камер); English has one/many.
        public static string Plural(long n, string ruOne, string ruFew, string ruMany, string enOne, string enMany, string ukOne, string ukFew, string ukMany)
        {
            if (Current == En) return n == 1 || n == -1 ? enOne : enMany;
            long a = Math.Abs(n) % 100, b = a % 10;
            int form = a >= 11 && a <= 14 ? 2 : b == 1 ? 0 : b >= 2 && b <= 4 ? 1 : 2;
            if (Current == Uk) return form == 0 ? ukOne : form == 1 ? ukFew : ukMany;
            return form == 0 ? ruOne : form == 1 ? ruFew : ruMany;
        }

        public static bool Set(int language)
        {
            if (language != Ru && language != En && language != Uk) language = En;
            if (language == Current) return false;
            Current = language; Version++;
            return true;
        }

        // Auto follows the language chosen in PEAK, then the system language; anything that is
        // neither Russian nor Ukrainian gets English.
        public static int Resolve(UiLanguage setting, string gameLanguage, string systemLanguage)
        {
            switch (setting)
            {
                case UiLanguage.English: return En;
                case UiLanguage.Russian: return Ru;
                case UiLanguage.Ukrainian: return Uk;
            }
            int game = FromName(gameLanguage);
            if (game >= 0) return game;
            int system = FromName(systemLanguage);
            return system >= 0 ? system : En;
        }

        // -1 when the name is empty or unknown to us as a language name.
        static int FromName(string name)
        {
            if (string.IsNullOrEmpty(name)) return -1;
            if (name.StartsWith("Russian", StringComparison.OrdinalIgnoreCase) || name.StartsWith("ru", StringComparison.OrdinalIgnoreCase)) return Ru;
            if (name.StartsWith("Ukrainian", StringComparison.OrdinalIgnoreCase) || name.StartsWith("uk", StringComparison.OrdinalIgnoreCase)) return Uk;
            return En;
        }
    }
}
