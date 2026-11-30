using System;
using System.Linq;

using uSync.BackOffice.SyncHandlers.Models;

namespace uSync.BackOffice.Extensions;

/// <summary>
///  helpers for working with <see cref="HandlerActions"/>.
/// </summary>
public static class HandlerActionsExtensions
{
    extension(HandlerActions)
    {
        /// <summary>
        ///  parse a value (e.g. from a request) into one of the named actions.
        /// </summary>
        /// <remarks>
        ///  only the exact name of an action is accepted. Enum.TryParse also takes numbers
        ///  and comma lists, and "Report,Import" combines into 3, which is Export.
        ///  (not called TryParse, because Enum.TryParse would be picked over it)
        /// </remarks>
        public static bool TryParseAction(string? value, out HandlerActions action)
        {
            if (value is not null && Enum.GetNames<HandlerActions>().Contains(value, StringComparer.Ordinal))
                return Enum.TryParse(value, out action);

            action = default;
            return false;
        }
    }
}
