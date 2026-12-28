; Unshipped analyzer release
; https://github.com/dotnet/roslyn-analyzers/blob/main/src/Microsoft.CodeAnalysis.Analyzers/ReleaseTrackingAnalyzers.Help.md

### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|-------
DN0001 | NodeGraph | Error | Node class must be partial
DN0002 | NodeGraph | Error | Node class must derive from NodeBase or TriggerBase
DN0003 | NodeGraph | Error | Port property must be a partial declaration
DN0004 | NodeGraph | Error | Duplicate port or parameter name
DN0005 | NodeGraph | Error | More than one primary input
DN0006 | NodeGraph | Error | Invalid node type id
DN0007 | NodeGraph | Error | Node class can't be nested, generic or abstract
DN0008 | NodeGraph | Error | Triggers can't declare input or output ports
DN0009 | NodeGraph | Error | Parameter and credential properties need a set accessor
DN0010 | NodeGraph | Error | Run listener class must implement IRunListener
DN0011 | NodeGraph | Error | Invalid run listener id
