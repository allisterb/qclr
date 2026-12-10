using System;

namespace QClr.Rt
{
    /// <summary>
    /// The method may allocate or free memory, or other kernel resources (channels, connections, mappings): itself,
    /// through a native function, or by calling another [Allocates] method. Start-up and shutdown code. QCLR2010 makes a
    /// method that calls one, takes its address or overrides it without being [Allocates] itself an error, so a method
    /// without the attribute is checked not to reach allocation through C#; native functions are trusted to be marked.
    /// On a property, it covers both accessors.
    /// </summary>
    [AttributeUsage(AttributeTargets.Method | AttributeTargets.Constructor | AttributeTargets.Property, Inherited = false)]
    public sealed class AllocatesAttribute : Attribute
    {
    }
}
