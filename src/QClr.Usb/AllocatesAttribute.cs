#if !QCLR_TIER0
using System;

namespace QClr.Rt
{
    /// <summary>
    /// QClr.Rt's [Allocates] (QCLR2010) for the net10.0 build, which doesn't reference QClr.Rt: the same name, so the
    /// marks compile in both.
    /// </summary>
    [AttributeUsage(AttributeTargets.Method | AttributeTargets.Constructor | AttributeTargets.Property, Inherited = false)]
    internal sealed class AllocatesAttribute : Attribute
    {
    }
}
#endif
