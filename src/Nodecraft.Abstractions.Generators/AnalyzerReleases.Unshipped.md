; Unshipped analyzer release
; https://github.com/dotnet/roslyn-analyzers/blob/main/src/Microsoft.CodeAnalysis.Analyzers/ReleaseTrackingAnalyzers.Help.md

### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|-------
DN0001 | Nodecraft | Error | Node class must be partial
DN0002 | Nodecraft | Error | Node class must derive from NodeBase or TriggerBase
DN0003 | Nodecraft | Error | Port property must be a partial declaration
DN0004 | Nodecraft | Error | Duplicate port or parameter name
DN0005 | Nodecraft | Error | More than one primary input
DN0006 | Nodecraft | Error | Invalid node type id
DN0007 | Nodecraft | Error | Node class can't be nested, generic or abstract
DN0008 | Nodecraft | Error | Triggers can't declare input or output ports
DN0009 | Nodecraft | Error | Parameter and credential properties need a set accessor
DN0010 | Nodecraft | Error | Run listener class must implement IRunListener
DN0011 | Nodecraft | Error | Invalid run listener id
