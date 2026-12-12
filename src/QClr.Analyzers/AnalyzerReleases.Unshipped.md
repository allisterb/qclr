; Unshipped analyzer release
; https://github.com/dotnet/roslyn-analyzers/blob/main/src/Microsoft.CodeAnalysis.Analyzers/ReleaseTrackingAnalyzers.Help.md

### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|-------
QCLR2001 | QClr.Tier0 | Error | Tier0Analyzer: heap objects (a warning in static initialization)
QCLR2002 | QClr.Tier0 | Error | Tier0Analyzer: arrays created at run time (a warning in static initialization)
QCLR2003 | QClr.Tier0 | Error | Tier0Analyzer: boxing
QCLR2004 | QClr.Tier0 | Error | Tier0Analyzer: delegates and events
QCLR2005 | QClr.Tier0 | Error | Tier0Analyzer: throw
QCLR2006 | QClr.Tier0 | Error | Tier0Analyzer: catch
QCLR2007 | QClr.Tier0 | Error | Tier0Analyzer: string concatenation, interpolation, equality and switches
QCLR2008 | QClr.Tier0 | Error | Tier0Analyzer: lock, async/await, typeof
QCLR2009 | QClr.Tier0 | Error | Tier0Analyzer: DllImport other than libc
QCLR2010 | QClr.Tier0 | Error | Tier0Analyzer: allocation reached outside [Allocates] code
QCLR2011 | QClr.Tier0 | Warning | Tier0Analyzer: unsafe code, a native import, or an Unsafe/MemoryMarshal call without a // SAFETY: comment (an error with QClrSafetyCommentsAsErrors)
