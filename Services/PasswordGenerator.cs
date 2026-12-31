using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;

namespace BrowserUI.Services;

public static class PasswordGenerator
{
    public static string Generate(int length = 20, bool lower = true, bool upper = true,
        bool digits = true, bool symbols = true, bool avoidAmbiguous = false)
    {
        if (length is < 12 or > 32) throw new ArgumentOutOfRangeException(nameof(length));
        var sets = new List<string>();
        if (lower) sets.Add("abcdefghijklmnopqrstuvwxyz");
        if (upper) sets.Add("ABCDEFGHIJKLMNOPQRSTUVWXYZ");
        if (digits) sets.Add("0123456789");
        if (symbols) sets.Add("!@#$%^&*()-_=+[]{};:,.?");
        if (sets.Count == 0) throw new ArgumentException("Select at least one set");
        if (avoidAmbiguous)
            sets = sets.Select(s => new string(s.Where(c => !"0O1lI".Contains(c)).ToArray())).ToList();

        var all = string.Concat(sets);
        var chars = new char[length];
        for (int i = 0; i < length; i++)
        {
            var set = i < sets.Count ? sets[i] : all;
            chars[i] = set[RandomNumberGenerator.GetInt32(set.Length)];
        }
        for (int i = length - 1; i > 0; i--)
        {
            int j = RandomNumberGenerator.GetInt32(i + 1);
            (chars[i], chars[j]) = (chars[j], chars[i]);
        }
        return new string(chars);
    }
}
