using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace Rhino.AI;

/// <summary>A Tool inside of an MCP</summary>
[Experimental("AI0001")]
public interface ITool
{

    /// <summary>1-128 characters, case-insensitive, only ASCII characters, No spaces, commas or other special characters besides _ and -</summary>
    public string Name { get; }
    
    /// <summary>A description of the tool</summary>
    public string Description { get; }
    
    /// <summary>A readonly tool does not make any changes to anything it interacts with</summary>
    public bool ReadOnly { get; }

    /// <summary>A destructive tool can alter a file, potentially irrevocably</summary>
    public bool Destructive { get; }

    /// <summary>The available arguments for the <see cref="ITool"/></summary>
    public ToolParameter[] Args { get; }

    /// <summary>
    /// A call to run the tool
    /// </summary>
    /// <param name="args">The arguments for the tool call</param>
    /// <param name="token">A cancellation token</param>
    /// <returns>The <see cref="ToolReturn"/></returns>
    public Task<ToolReturn> UseAsync(IReadOnlyList<IToolArg> args, CancellationToken token);

}


// Tool names (MCP spec 2025-11-25, Tools > Tool Names). All of these are SHOULD, not MUST:
// - 1 to 128 characters.
// - Case-sensitive.
// - Only ASCII letters, digits, _, - and ..
// - No spaces, commas or other special characters.
// - Unique within a server.

[Experimental("AI0001")]
public abstract record Tool : ITool
{

    public string Name { get; }

    public string Description { get; }

    public bool ReadOnly { get; }

    public bool Destructive { get; }

    public ToolParameter[] Args { get; }
    
    /// <summary>
    /// Constructs an MCP Tool
    /// </summary>
    /// <param name="name">The tool name, do not use spaces, a-z, 0-9 only</param>
    /// <param name="description">A short description of the tool and what it does</param>
    /// <param name="readOnly">True if the tool modifies anything</param>
    /// <param name="destructive">True if the tool delete anything</param>
    /// <param name="args">Input arguments for the tool</param>
    public Tool(string name, string description, bool readOnly, bool destructive, ToolParameter[] args)
    {
        Name = CorrectName(name);
        Description = description;
        ReadOnly = readOnly;
        Destructive = destructive;
        Args = args;
    }

    /// <summary>
    /// (MCP spec 2025-11-25, Tools > Tool Names). All of these MUST be
    /// - 1 to 128 characters.
    /// - Only ASCII letters, digits, _, -
    /// - No spaces, commas or other special characters.
    /// - Case sensitive (although for simplicity, this SDK is case insensitive)
    /// </summary>
    private static void ValidateName(string name)
    {
        if (name.Length > MaxNameLength) throw new ArgumentException($"Tool name must be at most {MaxNameLength} characters, got {name.Length}", nameof(name));
        if (!Regex.IsMatch(name, NamePattern)) throw new ArgumentException($"Tool name '{name}' may only contain ASCII letters, digits, _ and -", nameof(name));
    }

    private const int MaxNameLength = 128;

    private const string NamePattern = "^[A-Za-z0-9_-]+$";

    internal static bool IsCanonicalName(string name)
        => name.Length is > 0 and <= MaxNameLength && Regex.IsMatch(name, NamePattern) && !name.Contains("__");

    internal static string CorrectName(string name)
    {
#if NET48
        if (string.IsNullOrEmpty(name)) throw new ArgumentException("Value cannot be null or empty.", nameof(name));
#else
        ArgumentException.ThrowIfNullOrEmpty(name);
#endif
        name = name.Replace(' ', '_').Replace("__", "_");
        ValidateName(name);
        return name;
    }


    public abstract Task<ToolReturn> UseAsync(IReadOnlyList<IToolArg> args, CancellationToken token);

}

/// <summary>
/// A Tool parameter definition, a specification, not input
/// </summary>
[Experimental("AI0001")]
public readonly record struct ToolParameter
{

    /// <summary>The name of the tool</summary>
    public string Name { get; }
    
    /// <summary>A description of the tool type</summary>
    public string Description { get; }
    
    /// <summary>The argument type</summary>
    public ToolArgType Type { get; }
    
    /// <summary>Parameters the Tool call must fill out</summary>
    public bool Required { get;  }
    
    /// <summary>
    /// Creates a Tool Parameter
    /// </summary>
    /// <param name="name">The name of the tool. Please ensure the name uses between 1-128 characters, only ASCII characters, No spaces, commas or other special characters besides _</param>
    /// <param name="description">A description of the tool type</param>
    /// <param name="type">The argument type</param>
    /// <param name="required">Required parameters will be true</param>
    public ToolParameter(string name, string description, ToolArgType type, bool required)
    {
        Name = Tool.CorrectName(name);
        Description = description;
        Type = type;
        Required = required;
    }
    
}
