using System;
using System.IO;
using System.Collections.Generic;

namespace Rhino.AI.Models;

/// <summary>A Google Antigravity Desktop Model</summary>
internal sealed class AntigravityDesktopModel(string name, string? exePath, string? effort) : DesktopModel(name, "Google", exePath, effort)
{

    private static string UserConversations { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini", "antigravity-cli", "brain");

    internal static IReadOnlyList<string> GeneratedImageFolders(Guid sessionId) =>
    [
        AntigravityHome.ConversationFolder(sessionId),
        Path.Combine(UserConversations, sessionId.ToString()),
    ];

}
