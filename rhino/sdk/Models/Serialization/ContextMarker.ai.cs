namespace Rhino.AI.Models;

internal static class ContextMarker
{

    public static string Mark(ContextTurn context) => $"<system-reminder>{context.Data}</system-reminder>";

}
