# Dot-source this file to load the types in CaptureHost.cs into PowerShell 7.
Add-Type -Path (Join-Path $PSScriptRoot 'CaptureHost.cs') -ReferencedAssemblies @(
    'System.Runtime', 'System.Runtime.InteropServices', 'System.Memory', 'System.Collections', 'System.Linq', 'System.Threading', 'System.Threading.Thread'
    'System.Diagnostics.Process', 'System.ComponentModel.Primitives', 'Microsoft.Win32.Primitives', 'System.Drawing.Common'
    'System.Drawing.Primitives', 'System.Private.Windows.GdiPlus', 'System.Private.Windows.Core'
)
