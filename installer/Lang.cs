using System;
using System.Globalization;

namespace PeakWebcamSetup
{
    // Interface language. Every text a user can read is written at its place in all three languages:
    //     Lang.T("Установить","Install","Встановити")
    // so a missing translation cannot exist and the source stays searchable. A Russian or Ukrainian Windows gets
    // its language, any other gets English; --lang=ru|en|uk overrides the choice.
    internal static class Lang
    {
        private static volatile string current=FromSystem();
        // "ru", "en" or "uk".
        public static string Current {get{return current;}}
        public static string T(string ru,string en,string uk)
        {
            string language=current;
            return language=="ru"?ru:language=="uk"?uk:en;
        }
        public static void Force(string twoLetter){current=Normalize(twoLetter);}
        private static string FromSystem()
        {
            try{return Normalize(CultureInfo.CurrentUICulture.TwoLetterISOLanguageName);}
            catch(Exception){return "en";}
        }
        private static string Normalize(string twoLetter)
        {
            string name=(twoLetter??"").Trim().ToLowerInvariant();
            return name=="ru"?"ru":name=="uk"||name=="ua"?"uk":"en";
        }
    }
}
