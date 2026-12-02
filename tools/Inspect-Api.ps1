param([string]$Assembly='Assembly-CSharp.dll',[string[]]$Types=@('GUIManager','CharacterInput','MirrorCameraScript'),[switch]$Body,[string]$TypePattern)
$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot 'ReleaseLib.ps1')
Add-Type -Path (Join-Path $PwcGame 'BepInEx\core\Mono.Cecil.dll')
$a=[Mono.Cecil.AssemblyDefinition]::ReadAssembly((Join-Path $PwcGame ('PEAK_Data\Managed\'+$Assembly)))
foreach($t in $a.MainModule.Types | Where-Object { if($TypePattern){$_.FullName -match $TypePattern}else{$_.Name -in $Types -or $_.FullName -in $Types} }) {
    $t.FullName
    foreach($f in $t.Fields){ 'FIELD '+$f.FullName+' public='+$f.IsPublic }
    foreach($p in $t.Properties){ 'PROPERTY '+$p.FullName }
    foreach($m in $t.Methods){
        'METHOD '+$m.FullName
        if($Body -and $m.HasBody){ foreach($i in $m.Body.Instructions){ $i.ToString() } }
    }
}
$a.Dispose()
