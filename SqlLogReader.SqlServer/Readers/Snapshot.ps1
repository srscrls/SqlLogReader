# Embedded Windows PowerShell helper. Only a generated pipe name is substituted.
$ErrorActionPreference = 'Stop'
$pipe = [IO.Pipes.NamedPipeClientStream]::new('.', '__PIPE__', [IO.Pipes.PipeDirection]::InOut)
$pipe.Connect(15000)
$inputReader = [IO.StreamReader]::new($pipe, [Text.Encoding]::ASCII)
$outputWriter = [IO.StreamWriter]::new($pipe, [Text.Encoding]::ASCII)
$outputWriter.AutoFlush = $false
$id = $null
$status = 'OK'
$results = [Collections.Generic.List[string]]::new()
try {
    $path = [Text.Encoding]::Unicode.GetString([Convert]::FromBase64String($inputReader.ReadLine()))
    $count = [int]$inputReader.ReadLine()
    if ($path -notmatch '^[a-z]:\\[^:]+\.ldf$' -or [IO.Path]::GetFullPath($path) -ne $path -or
        $count -lt 1 -or $count -gt 10000) { throw 'Invalid log request.' }
    $requests = for ($i = 0; $i -lt $count; $i++) {
        $line = $inputReader.ReadLine()
        if (!$line) { throw 'Incomplete snapshot request.' }
        $line
    }
    Add-Type -Namespace SqlLogReader -Name Native -MemberDefinition @'
[System.Runtime.InteropServices.DllImport("kernel32.dll",CharSet=System.Runtime.InteropServices.CharSet.Unicode,SetLastError=true)]
public static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(string path,uint access,uint share,System.IntPtr security,uint disposition,uint flags,System.IntPtr template);
'@
    $result = ([wmiclass]'root\cimv2:Win32_ShadowCopy').Create($path.Substring(0,3),'ClientAccessible')
    if ($result.ReturnValue -ne 0) { throw ('VSS creation failed with code ' + $result.ReturnValue) }
    $id = $result.ShadowID
    $snapshot = Get-WmiObject Win32_ShadowCopy | Where-Object { $_.ID -eq $id }
    if (!$snapshot) { throw 'Snapshot unavailable.' }
    $handle = [SqlLogReader.Native]::CreateFileW($snapshot.DeviceObject + $path.Substring(2),2147483648,7,[IntPtr]::Zero,3,0,[IntPtr]::Zero)
    if ($handle.IsInvalid) { throw 'Cannot open the snapshot log.' }
    $file = [IO.FileStream]::new($handle,[IO.FileAccess]::Read,4096,$false)
    try {
        $buffer = New-Object byte[] 65536
        $latin = [Text.Encoding]::GetEncoding(28591)
        foreach ($request in $requests) {
            $offset, $recordSize, $prefix = $request.Split(' ')
            $recordSize = [int]$recordSize
            if ($recordSize -notin 8116,16156,16184) { throw 'Invalid record length.' }
            $key = [Convert]::FromBase64String($prefix)
            if ($key.Length -ne 128) { throw 'Invalid record prefix.' }
            $file.Position = [long]$offset
            $length = $file.Read($buffer,0,$buffer.Length)
            # Undo sector stamps before looking for the record. A stamp
            # may fall inside either the search prefix or the missing tail.
            if ($length -lt 72 -or [BitConverter]::ToUInt16($buffer,0) -ne 80) { $results.Add('-'); continue }
            $size = [BitConverter]::ToUInt16($buffer,6)
            $used = [BitConverter]::ToUInt16($buffer,4)
            if ($size -gt $length -or $size % 512 -ne 0 -or $used -gt $size - $size / 512) {
                $results.Add('-'); continue
            }
            for ($pos = 512; $pos -lt $size; $pos += 512) {
                $buffer[$pos] = $buffer[$size - 1 - $pos / 512]
            }
            $length = $used
            $start = $latin.GetString($buffer,0,$length).IndexOf($latin.GetString($key),[StringComparison]::Ordinal)
            if ($start -lt 0 -or $start + $recordSize -gt $length) { $results.Add('-') }
            else { $results.Add([Convert]::ToBase64String($buffer,$start,$recordSize)) }
        }
    } finally { $file.Dispose() }
} catch { $status = 'ERROR ' + $_.Exception.Message }
finally {
    if ($id) {
        try {
            $mine = Get-WmiObject Win32_ShadowCopy | Where-Object { $_.ID -eq $id }
            if ($mine) { $mine.Delete() }
            if (Get-WmiObject Win32_ShadowCopy | Where-Object { $_.ID -eq $id }) { throw 'Snapshot remains.' }
        } catch { $status = 'ERROR Check VSS cleanup for ' + $id + ' ' + $_.Exception.Message }
    }
}
if ($status -eq 'OK') { foreach ($line in $results) { $outputWriter.WriteLine($line) } }
$outputWriter.WriteLine($status)
$outputWriter.Flush()
$pipe.Dispose()
