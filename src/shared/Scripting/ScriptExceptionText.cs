using System;
using System.Collections.Generic;
using System.Reflection;

namespace Bimwright.Dwg.Plugin.Scripting
{
    /// <summary>
    /// Text for a script engine failure: every exception in the inner chain, so a load failure
    /// reports the assembly that could not be bound instead of only the outer type initializer.
    /// </summary>
    internal static class ScriptExceptionText
    {
        private const int MaxDepth = 6;

        internal static string Describe(Exception exception)
        {
            var parts = new List<string>();
            var current = exception;
            while (current != null && parts.Count < MaxDepth)
            {
                // Wrappers that add nothing a reader needs.
                if ((current is AggregateException || current is TargetInvocationException) && current.InnerException != null)
                {
                    current = current.InnerException;
                    continue;
                }
                parts.Add(current.GetType().Name + ": " + current.Message);
                current = current.InnerException;
            }
            return string.Join(" -> ", parts);
        }
    }
}
