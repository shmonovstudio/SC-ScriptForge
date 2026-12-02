# Static preflight for AI-written PowerShell. Nothing from the submitted source is executed:
# only literal names are compared with the local command table, COM registry and CIM schema.
# The app passes the source as -Source (see PowerShellDependencyService); run directly, it reads stdin.
param([string]$Source)
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
$ErrorActionPreference = 'Stop'
if ([string]::IsNullOrEmpty($Source)) { [Console]::InputEncoding = [Text.UTF8Encoding]::new($false); $Source = [Console]::In.ReadToEnd() }
$source = $Source.TrimStart([char]0xFEFF)
$useEnglish = $env:SC_SCRIPTFORGE_LANGUAGE -eq 'en'
function T([string]$russian, [string]$english) { if ($useEnglish) { $english } else { $russian } }
$tokens = $null; $parseErrors = $null
$ast = [Management.Automation.Language.Parser]::ParseInput($source, [ref]$tokens, [ref]$parseErrors)
$issues = [Collections.Generic.List[string]]::new()
$notes = [Collections.Generic.List[string]]::new()
$seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
$checks = 0
$cimCommands = @('Get-CimInstance', 'Get-WmiObject', 'gcim', 'gwmi')
$remoteParameters = @('ComputerName', 'CimSession', 'Session', 'Credential', 'Query')
$builtinMembers = @('PSComputerName', 'CimClass', 'CimInstanceProperties', 'CimSystemProperties', 'Count', 'Length', 'PSObject', 'PSTypeNames', 'PSBase', 'PSAdapted', 'PSExtended')
# Real Microsoft or widely used modules that are often absent on an admin workstation.
# A missing one is reported as a limitation, not as an invented module.
$optionalModules = '^(ActiveDirectory|ADDSDeployment|GroupPolicy|DnsServer|DhcpServer|Hyper-V|FailoverClusters|ServerManager|WebAdministration|IISAdministration|SqlServer|SQLPS|UpdateServices|RemoteDesktop|ExchangeOnlineManagement|MicrosoftTeams|PSWindowsUpdate|Az(\..+)?|Microsoft\.Graph(\..+)?|PnP\.PowerShell|VMware\..+)$'
$optionalNouns = '^(AD[A-Z]|Gp[A-Z]|GPO|DnsServer|DhcpServer|VM|Cluster|WindowsFeature|WebApp|Website|IIS|Sql|Wsus|RD[A-Z]|Az[A-Z]|Mg[A-Z]|Mailbox|Exo|Team|PnP|WU)'
$helpKeywords = '^\.(SYNOPSIS|DESCRIPTION|PARAMETER|EXAMPLE|INPUTS|OUTPUTS|NOTES|LINK|COMPONENT|ROLE|FUNCTIONALITY)$'

function Literal($node) {
    if ($node -is [Management.Automation.Language.StringConstantExpressionAst]) { return $node.Value }
    return $null
}
function Arguments($command) {
    $named = @{}; $positional = [Collections.Generic.List[string]]::new()
    for ($index = 1; $index -lt $command.CommandElements.Count; $index++) {
        $element = $command.CommandElements[$index]
        if ($element -is [Management.Automation.Language.CommandParameterAst]) {
            $name = $element.ParameterName
            $value = $null
            if ($element.Argument) { $value = Literal $element.Argument }
            elseif ($index + 1 -lt $command.CommandElements.Count -and $command.CommandElements[$index + 1] -isnot [Management.Automation.Language.CommandParameterAst]) {
                $index++; $value = Literal $command.CommandElements[$index]
            }
            $named[$name] = $value
        } else {
            $value = Literal $element
            if ($null -ne $value) { $positional.Add($value) }
        }
    }
    return @{ Named = $named; Positional = $positional }
}
function VarName($variable) { return ($variable.VariablePath.UserPath -replace '^(global|script|local|private|using):', '') }
function CommandName($command) {
    $name = $command.GetCommandName()
    if (-not $name) { return $null }
    return ($name -split '\\')[-1]
}
function SelectedProperties($command) {
    $pipeline = $command.Parent
    if ($pipeline -isnot [Management.Automation.Language.PipelineAst]) { return }
    $position = [array]::IndexOf(@($pipeline.PipelineElements), $command)
    if ($position -lt 0 -or $position + 1 -ge $pipeline.PipelineElements.Count) { return }
    $select = $pipeline.PipelineElements[$position + 1]
    if ($select -isnot [Management.Automation.Language.CommandAst] -or $select.GetCommandName() -notin @('Select-Object', 'select')) { return }
    $reading = $true
    foreach ($element in @($select.CommandElements | Select-Object -Skip 1)) {
        if ($element -is [Management.Automation.Language.CommandParameterAst]) {
            $reading = $element.ParameterName -eq 'Property'
            if ($reading -and $element.Argument) { Literal $element.Argument }
        } elseif ($reading) {
            if ($element -is [Management.Automation.Language.ArrayLiteralAst]) { foreach ($item in $element.Elements) { Literal $item } }
            else { Literal $element }
        }
    }
}

# --- CIM schema cache --------------------------------------------------------------------------
$schemas = @{}
function Schema([string]$namespace, [string]$class) {
    $key = "$namespace\$class"
    if ($schemas.ContainsKey($key)) { return $schemas[$key] }
    $entry = $null
    try {
        $entry = @{ Exists = $true; Class = (Get-CimClass -Namespace $namespace -ClassName $class -ErrorAction Stop); Derived = $null }
        $entry.Properties = @($entry.Class.CimClassProperties.Name)
    } catch {
        if ($_.Exception -is [Microsoft.Management.Infrastructure.CimException] -and [int]$_.Exception.NativeErrorCode -in @(3, 5, 6)) { $entry = @{ Exists = $false } }
    }
    $schemas[$key] = $entry
    return $entry
}
# Queries can return subclasses (Win32_Account -> Win32_UserAccount). Their fields are valid too.
function KnownProperty([string]$namespace, [string]$class, [string]$property) {
    if ($property -in $builtinMembers -or $property -like '__*') { return $true }
    $schema = Schema $namespace $class
    if (-not $schema -or -not $schema.Exists) { return $true }
    if ($property -in $schema.Properties) { return $true }
    if ($null -eq $schema.Derived) {
        $schema.Derived = @()
        try {
            $schema.Derived = @(Get-CimInstance -Namespace $namespace -Query "SELECT * FROM meta_class WHERE __THIS ISA '$class'" -ErrorAction Stop |
                ForEach-Object { $_.CimClass.CimClassProperties.Name } | Select-Object -Unique)
        } catch { $schema.Derived = @() }
    }
    return $property -in $schema.Derived
}
function CimTarget($command) {
    $name = CommandName $command
    if ($name -notin $cimCommands) { return $null }
    $arguments = Arguments $command
    if ($arguments.Named.ContainsKey('Query')) { return $null }
    $class = if ($arguments.Named.ContainsKey('ClassName')) { $arguments.Named.ClassName } elseif ($arguments.Named.ContainsKey('Class')) { $arguments.Named.Class } elseif ($arguments.Positional.Count) { $arguments.Positional[0] } else { $null }
    $namespace = if ($arguments.Named.ContainsKey('Namespace')) { $arguments.Named.Namespace } else { 'root\cimv2' }
    if (-not $class -or $class -notmatch '^[A-Za-z_][A-Za-z0-9_]*$' -or -not $namespace -or $namespace -notmatch '^root[\\/][A-Za-z0-9_\\/]+$') { return $null }
    return @{ Namespace = ($namespace -replace '/', '\'); Class = $class }
}

# --- Module and CIM call checks (original preflight) -----------------------------------------
$functions = @($ast.FindAll({ param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] }, $true) | ForEach-Object { ($_.Name -split ':')[-1] })
$commands = @($ast.FindAll({ param($node) $node -is [Management.Automation.Language.CommandAst] }, $true))
$unverifiedImports = $false
foreach ($command in $commands) {
    $name = $command.GetCommandName()
    if (-not $name -or $functions -contains $name) { continue }
    $name = ($name -split '\\')[-1]
    if ($name -notin @('Import-Module', 'ipmo') + $cimCommands) { continue }
    $checks++
    if ($checks -gt 16) { $notes.Add((T 'Достигнут лимит проверки зависимостей. Остальные вызовы не проверялись.' 'The dependency check limit was reached. Remaining calls were not checked.')); break }
    $arguments = Arguments $command
    $line = $command.Extent.StartLineNumber
    if ($name -in @('Import-Module', 'ipmo')) {
        $module = if ($arguments.Named.ContainsKey('Name')) { $arguments.Named.Name } elseif ($arguments.Positional.Count) { $arguments.Positional[0] } else { $null }
        if (-not $module -or $module -notmatch '^[A-Za-z0-9_.-]+$') { $unverifiedImports = $true; continue }
        if (-not $seen.Add('module:' + $module)) { continue }
        if (-not (Get-Module -ListAvailable -Name $module)) {
            $unverifiedImports = $true
            if ($module -match $optionalModules) {
                $notes.Add((T "Строка $line : модуль $module не установлен на этом компьютере. Это настоящий модуль, но скрипт заработает только там, где он установлен." "Line $line : module $module is not installed on this computer. It is a real module, but the script will only work where it is installed."))
                continue
            }
            $message = T "Строка $line : Import-Module $module — такой модуль не найден в выбранном PowerShell." "Line $line : Import-Module $module — no such module was found in the selected PowerShell."
            if ($module -in @('System.Management', 'System.Diagnostics')) {
                $message += T ' Это пространство имён .NET, а не необходимый модуль для Get-CimInstance. Не заменяй его другим выдуманным импортом; для этих CIM-запросов дополнительный Import-Module не нужен.' ' This is a .NET namespace, not a module Get-CimInstance needs. Do not replace it with another invented import; these CIM queries need no Import-Module.'
            }
            $issues.Add($message)
        }
        continue
    }
    # Inspect local schema only. Never connect to a target taken from the submitted script.
    if (@($arguments.Named.Keys | Where-Object { $_ -in $remoteParameters }).Count -gt 0) {
        $notes.Add((T "Строка $line : удалённый или произвольный WMI-запрос не проверялся." "Line $line : a remote or arbitrary WMI query was not checked.")); continue
    }
    $target = CimTarget $command
    $literalClass = if ($arguments.Named.ContainsKey('ClassName')) { $arguments.Named.ClassName } elseif ($arguments.Named.ContainsKey('Class')) { $arguments.Named.Class } elseif ($arguments.Positional.Count) { $arguments.Positional[0] }
    if ($literalClass -match '^(root(?:[\\/][A-Za-z0-9_]+)+)[\\/:]([A-Za-z_][A-Za-z0-9_]*)$') {
        $issues.Add((T "Строка $line : пространство имён указано внутри имени класса ($literalClass) — такой класс не будет найден. Пиши -Namespace $($Matches[1] -replace '/', '\') -ClassName $($Matches[2])." "Line $line : the namespace is part of the class name ($literalClass), so the class will not be found. Write -Namespace $($Matches[1] -replace '/', '\') -ClassName $($Matches[2])."))
        continue
    }
    if (-not $target) { $notes.Add((T "Строка $line : динамическое имя класса или пространства имён не проверялось." "Line $line : a dynamic class or namespace name was not checked.")); continue }
    $class = $target.Class; $namespace = $target.Namespace
    $schema = Schema $namespace $class
    if ($schema -and $schema.Exists) {
        $properties = $schema.Properties
        $selected = @(SelectedProperties $command | Where-Object { $_ -and $_ -notmatch '[*?]' })
        $filter = $arguments.Named.Filter
        $filterProperties = @()
        if ($filter) {
            $withoutValues = $filter -replace "'(?:[^']|'')*'|""(?:[^""]|"""")*""", "''"
            $filterProperties = @([regex]::Matches($withoutValues, '(?i)\b([a-z_]\w*)\s*(?:=|<>|!=|<=|>=|<|>|\blike\b|\bis\b)') | ForEach-Object { $_.Groups[1].Value })
            foreach ($comparison in [regex]::Matches($withoutValues, '(?i)\b([a-z_]\w*)\s*(?:=|<>|!=|<=|>=|<|>)\s*(-?\d+(?:\.\d+)?)\b')) {
                $property = $schema.Class.CimClassProperties | Where-Object { $_.Name -eq $comparison.Groups[1].Value } | Select-Object -First 1
                if ($property -and [string]$property.CimType -eq 'String') {
                    $issues.Add((T "Строка $line : поле $class.$($property.Name) имеет тип String, но в фильтре сравнивается с числом $($comparison.Groups[2].Value). Не придумывай значение фильтра. Если у нового класса нет эквивалента исходному условию, убери это условие и объясни ограничение." "Line $line : field $class.$($property.Name) is a String, but the filter compares it with the number $($comparison.Groups[2].Value). Do not invent a filter value. If the new class has no equivalent of the original condition, remove it and explain the limitation."))
                }
            }
        }
        $missing = @(@($selected) + @($filterProperties) | Where-Object { -not (KnownProperty $namespace $class $_) } | Select-Object -Unique)
        if ($missing.Count) {
            $issues.Add((T "Строка $line : класс $namespace\$class существует, но у него нет полей: $($missing -join ', '). Доступные поля: $(($properties | Select-Object -First 28) -join ', ')." "Line $line : class $namespace\$class exists, but it has no fields: $($missing -join ', '). Available fields: $(($properties | Select-Object -First 28) -join ', ')."))
        }
    } elseif ($schema -and -not $schema.Exists) {
        if ($namespace -ne 'root\cimv2') {
            # Driver-provided namespaces (root\wmi battery, monitor classes) exist only on matching hardware.
            $notes.Add((T "Строка $line : класс $namespace\$class не найден на этом компьютере. Классы вне root\cimv2 часто предоставляются драйверами и есть только на подходящем оборудовании; обработай случай, когда данных нет." "Line $line : class $namespace\$class was not found on this computer. Classes outside root\cimv2 are often provided by drivers and exist only on matching hardware; handle the case when there is no data."))
            continue
        }
        $message = T "Строка $line : класс $namespace\$class не существует на этом компьютере." "Line $line : class $namespace\$class does not exist on this computer."
        if ($class -match 'Monitor') {
            $message += T ' Для сведений о мониторах используй проверенный класс root\cimv2:Win32_DesktopMonitor с полями Name, MonitorManufacturer, MonitorType, Status; у него нет Connected, Model, Manufacturer и VideoBus. Не заменяй Connected=true на Status=1: Status имеет строковый тип, для простой инвентаризации фильтр нужно убрать. Для активных мониторов подходит root\wmi:WmiMonitorID с Active, UserFriendlyName, ManufacturerName (последние два — массивы кодов символов).' ' For monitor details use the verified class root\cimv2:Win32_DesktopMonitor with fields Name, MonitorManufacturer, MonitorType, Status; it has no Connected, Model, Manufacturer or VideoBus. Do not replace Connected=true with Status=1: Status is a string, so for a simple inventory remove the filter. For active monitors use root\wmi:WmiMonitorID with Active, UserFriendlyName, ManufacturerName (the last two are arrays of character codes).'
        }
        $issues.Add($message)
    } else { $notes.Add((T "Строка $line : проверить метаданные $namespace\$class не удалось. Это не подтверждение корректности вызова." "Line $line : could not read the metadata of $namespace\$class. This does not confirm the call is correct.")) }
}

# --- Broken comment-based help (for example "#<#" instead of "<#") ------------------------------
$helpCommand = $commands | Where-Object { $_.GetCommandName() -match $helpKeywords } | Select-Object -First 1
if ($helpCommand) {
    $issues.Add((T "Строка $($helpCommand.Extent.StartLineNumber) : $($helpCommand.GetCommandName()) выполняется как команда — справка не закомментирована. Начни каждую строку справки с # (например «# .SYNOPSIS») либо открой блок строкой ровно <# (без # перед ней) и закрой строкой #>." "Line $($helpCommand.Extent.StartLineNumber) : $($helpCommand.GetCommandName()) runs as a command — the help is not commented out. Start every help line with # (for example `"# .SYNOPSIS`") or open a block with a line that is exactly <# (no # before it) and close it with #>."))
}
# Prose left outside a comment ("Показывает заряд батареи.") parses as a command call and fails at run time.
$functionNames = @($ast.FindAll({ param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] }, $true) | ForEach-Object { ($_.Name -split ':')[-1] })
$prose = $commands | Where-Object { $_.GetCommandName() -match '^[\p{IsCyrillic}][\p{IsCyrillic}\w]*$' -and $_.GetCommandName() -notin $functionNames } | Select-Object -First 1
if ($prose -and -not $helpCommand) {
    $text = $prose.Extent.Text; if ($text.Length -gt 60) { $text = $text.Substring(0, 60) + '…' }
    $issues.Add((T "Строка $($prose.Extent.StartLineNumber) : текст «$text» выполняется как команда. Пояснения и справку оформляй комментариями: каждая такая строка должна начинаться с #." "Line $($prose.Extent.StartLineNumber) : the text `"$text`" runs as a command. Write explanations and help as comments: every such line must start with #."))
}

# --- COM objects ---------------------------------------------------------------------------------
foreach ($command in $commands) {
    if ((CommandName $command) -ne 'New-Object') { continue }
    $arguments = Arguments $command
    $key = @($arguments.Named.Keys | Where-Object { 'ComObject' -like "$_*" -and $_.Length -ge 3 }) | Select-Object -First 1
    if (-not $key) { continue }
    $progId = $arguments.Named[$key]
    if (-not $progId -or $progId -notmatch '^[A-Za-z0-9_.]+$' -or -not $seen.Add('com:' + $progId)) { continue }
    $registered = $false
    foreach ($path in @("$progId\CLSID", "$progId\CurVer")) {
        $registryKey = [Microsoft.Win32.Registry]::ClassesRoot.OpenSubKey($path)
        if ($registryKey) { $registered = $true; $registryKey.Close(); break }
    }
    if (-not $registered) {
        $message = T "Строка $($command.Extent.StartLineNumber) : COM-объект $progId не зарегистрирован в Windows (New-Object -ComObject завершится ошибкой)." "Line $($command.Extent.StartLineNumber) : COM object $progId is not registered in Windows (New-Object -ComObject will fail)."
        if ($progId -match '(?i)wmi|win32_|cim') { $message += T ' WMI-классы не создаются через COM: используй Get-CimInstance -ClassName <класс>.' ' WMI classes are not created through COM: use Get-CimInstance -ClassName <class>.' }
        $issues.Add($message)
    }
}

# --- Members read from CIM results ---------------------------------------------------------------
# PowerShell returns $null for a missing property without any error, so an invented field
# silently produces empty or wrong output. Track variables that only ever hold CIM results.
$shapeKeepers = @('Where-Object', 'where', '?', 'Sort-Object', 'sort')
function ShapePreserving($element) {
    if ($element -isnot [Management.Automation.Language.CommandAst]) { return $false }
    $name = CommandName $element
    if ($name -in $shapeKeepers) { return $true }
    if ($name -notin @('Select-Object', 'select')) { return $false }
    # Only -First/-Last/-Skip/-Unique/-Index keep the objects; any positional value is -Property.
    $items = @($element.CommandElements | Select-Object -Skip 1)
    for ($index = 0; $index -lt $items.Count; $index++) {
        $item = $items[$index]
        if ($item -isnot [Management.Automation.Language.CommandParameterAst]) { return $false }
        if ($item.ParameterName -notin @('First', 'Last', 'Skip', 'Unique', 'Index')) { return $false }
        if (-not $item.Argument -and $item.ParameterName -ne 'Unique') { $index++ }
    }
    return $true
}
$tracked = @{}
function Resolve($node) {
    if ($null -eq $node) { return $null }
    if ($node -is [Management.Automation.Language.PipelineAst]) {
        $elements = @($node.PipelineElements)
        $shape = Resolve $elements[0]
        if (-not $shape) { return $null }
        foreach ($element in @($elements | Select-Object -Skip 1)) { if (-not (ShapePreserving $element)) { return $null } }
        return $shape
    }
    if ($node -is [Management.Automation.Language.CommandAst]) { return CimTarget $node }
    if ($node -is [Management.Automation.Language.CommandExpressionAst]) { return Resolve $node.Expression }
    if ($node -is [Management.Automation.Language.VariableExpressionAst]) { return $tracked[(VarName $node)] }
    if ($node -is [Management.Automation.Language.IndexExpressionAst]) { return Resolve $node.Target }
    if ($node -is [Management.Automation.Language.ParenExpressionAst]) { return Resolve $node.Pipeline }
    if ($node -is [Management.Automation.Language.ConvertExpressionAst]) { return Resolve $node.Child }
    if ($node -is [Management.Automation.Language.ArrayExpressionAst] -and $node.SubExpression.Statements.Count -eq 1) { return Resolve $node.SubExpression.Statements[0] }
    return $null
}
function AssignedName($left) {
    while ($left -is [Management.Automation.Language.ConvertExpressionAst] -or $left -is [Management.Automation.Language.AttributedExpressionAst]) { $left = $left.Child }
    if ($left -is [Management.Automation.Language.VariableExpressionAst]) { return (VarName $left) }
    return $null
}
$bindings = @{}
function Bind([string]$name, $source) {
    if (-not $name) { return }
    if (-not $bindings.ContainsKey($name)) { $bindings[$name] = [Collections.Generic.List[object]]::new() }
    $bindings[$name].Add($source)
}
foreach ($assignment in $ast.FindAll({ param($node) $node -is [Management.Automation.Language.AssignmentStatementAst] }, $true)) {
    $name = AssignedName $assignment.Left
    if ([string]$assignment.Operator -eq 'Equals') { Bind $name $assignment.Right } else { Bind $name $null }
}
foreach ($loop in $ast.FindAll({ param($node) $node -is [Management.Automation.Language.ForEachStatementAst] }, $true)) { Bind (VarName $loop.Variable) $loop.Condition }
foreach ($parameter in $ast.FindAll({ param($node) $node -is [Management.Automation.Language.ParameterAst] }, $true)) { Bind (VarName $parameter.Name) $null }
# Resolve chains such as $all = Get-CimInstance ...; $first = $all | Select-Object -First 1; foreach ($x in $all).
for ($pass = 0; $pass -lt 4; $pass++) {
    foreach ($name in @($bindings.Keys)) {
        if ($name -in @('_', 'PSItem', 'this')) { continue }
        $shapes = @($bindings[$name] | ForEach-Object { Resolve $_ })
        $first = $shapes[0]
        $same = $first -and @($shapes | Where-Object { -not $_ -or $_.Namespace -ne $first.Namespace -or $_.Class -ne $first.Class }).Count -eq 0
        if ($same) { $tracked[$name] = $first } else { $tracked.Remove($name) }
    }
}
$missingMembers = [ordered]@{}
function Report($shape, [string]$property, [int]$line, [string]$expression) {
    if (-not $property -or $property -match '[*?]' -or (KnownProperty $shape.Namespace $shape.Class $property)) { return }
    $key = "$($shape.Namespace)\$($shape.Class)"
    if (-not $missingMembers.Contains($key)) { $missingMembers[$key] = @{ Shape = $shape; Items = [ordered]@{} } }
    if (-not $missingMembers[$key].Items.Contains($property)) { $missingMembers[$key].Items[$property] = "$line ($expression)" }
}
function OwnBlock($node, $block) {
    for ($parent = $node.Parent; $parent; $parent = $parent.Parent) {
        if ($parent -is [Management.Automation.Language.ScriptBlockExpressionAst]) { return $parent -eq $block }
    }
    return $false
}
foreach ($member in $ast.FindAll({ param($node) $node -is [Management.Automation.Language.MemberExpressionAst] -and $node -isnot [Management.Automation.Language.InvokeMemberExpressionAst] -and -not $node.Static }, $true)) {
    $inner = $member.Expression
    # $battery.BatteryStatus.RemainingCapacity: a property of a numeric or boolean CIM field is always $null.
    if ($inner -is [Management.Automation.Language.MemberExpressionAst] -and $inner -isnot [Management.Automation.Language.InvokeMemberExpressionAst] -and $inner.Expression -is [Management.Automation.Language.VariableExpressionAst]) {
        $shape = $tracked[(VarName $inner.Expression)]
        $field = Literal $inner.Member; $nested = Literal $member.Member
        if (-not $shape -or -not $field -or -not $nested -or $nested -in @('Count', 'Length')) { continue }
        $schema = Schema $shape.Namespace $shape.Class
        if (-not $schema -or -not $schema.Exists) { continue }
        $type = [string](@($schema.Class.CimClassProperties | Where-Object { $_.Name -eq $field }) | Select-Object -First 1).CimType
        if ($type -match '^(UInt|SInt|Real|Boolean)') {
            $issues.Add((T "Строка $($member.Extent.StartLineNumber) : $($member.Extent.Text) — поле $($shape.Class).$field имеет тип $type (число или логическое значение), у него нет свойства $nested, поэтому результат всегда `$null. Если нужны другие данные, получи их отдельным запросом к классу, где они есть." "Line $($member.Extent.StartLineNumber) : $($member.Extent.Text) — field $($shape.Class).$field is a $type (a number or boolean) and has no property $nested, so the result is always `$null. If you need other data, query the class that actually has it."))
        }
        continue
    }
    if ($inner -isnot [Management.Automation.Language.VariableExpressionAst]) { continue }
    $shape = $tracked[(VarName $inner)]
    if ($shape) { Report $shape (Literal $member.Member) $member.Extent.StartLineNumber $member.Extent.Text }
}
# $_ inside Where-Object / ForEach-Object / Sort-Object right after a CIM query or tracked variable.
foreach ($pipeline in $ast.FindAll({ param($node) $node -is [Management.Automation.Language.PipelineAst] }, $true)) {
    $elements = @($pipeline.PipelineElements)
    if ($elements.Count -lt 2) { continue }
    $shape = Resolve $elements[0]
    if (-not $shape) { continue }
    for ($index = 1; $index -lt $elements.Count; $index++) {
        $element = $elements[$index]
        if ($element -isnot [Management.Automation.Language.CommandAst]) { break }
        $name = CommandName $element
        $positional = @($element.CommandElements | Select-Object -Skip 1)
        foreach ($block in @($positional | Where-Object { $_ -is [Management.Automation.Language.ScriptBlockExpressionAst] })) {
            foreach ($member in $block.FindAll({ param($node) $node -is [Management.Automation.Language.MemberExpressionAst] -and $node -isnot [Management.Automation.Language.InvokeMemberExpressionAst] -and $node.Expression -is [Management.Automation.Language.VariableExpressionAst] -and (VarName $node.Expression) -in @('_', 'PSItem') }, $true)) {
                if (OwnBlock $member $block) { Report $shape (Literal $member.Member) $member.Extent.StartLineNumber $member.Extent.Text }
            }
        }
        # Simplified syntax: Where-Object Name -eq 'x', Sort-Object Name.
        if ($name -in $shapeKeepers -and $positional.Count -and $positional[0] -is [Management.Automation.Language.StringConstantExpressionAst] -and $positional[0].StringConstantType -eq 'BareWord') {
            Report $shape $positional[0].Value $element.Extent.StartLineNumber $element.Extent.Text
        }
        # Select-Object right after the CIM command is already checked above.
        if ($name -in @('Select-Object', 'select') -and -not ($index -eq 1 -and $elements[0] -is [Management.Automation.Language.CommandAst])) {
            $reading = $true
            foreach ($item in $positional) {
                if ($item -is [Management.Automation.Language.CommandParameterAst]) {
                    $reading = $item.ParameterName -in @('Property', 'ExpandProperty')
                    if ($reading -and $item.Argument) { Report $shape (Literal $item.Argument) $element.Extent.StartLineNumber $element.Extent.Text }
                } elseif ($reading) {
                    $values = if ($item -is [Management.Automation.Language.ArrayLiteralAst]) { $item.Elements } else { @($item) }
                    foreach ($value in $values) { Report $shape (Literal $value) $element.Extent.StartLineNumber $element.Extent.Text }
                }
            }
        }
        if (-not (ShapePreserving $element) -and $name -notin @('ForEach-Object', 'foreach', '%')) { break }
        if ($name -in @('ForEach-Object', 'foreach', '%')) { break }
    }
}
foreach ($entry in $missingMembers.Values) {
    $namespace = $entry.Shape.Namespace; $class = $entry.Shape.Class
    $used = @($entry.Items.Keys | ForEach-Object { "$_ — $(T 'строка' 'line') $($entry.Items[$_])" }) -join '; '
    $available = (Schema $namespace $class).Properties | Select-Object -First 32
    $issues.Add((T "У класса $namespace\$class нет свойств: $used. PowerShell вернёт для них `$null без ошибки, поэтому результат будет пустым или неверным. Используй только настоящие поля: $($available -join ', ')." "Class $namespace\$class has no properties: $used. PowerShell returns `$null for them without an error, so the output will be empty or wrong. Use only real fields: $($available -join ', ')."))
}

# --- Commands that do not exist ------------------------------------------------------------------
$aliases = @($commands | Where-Object { (CommandName $_) -in @('Set-Alias', 'New-Alias', 'sal', 'nal') } | ForEach-Object {
    $arguments = Arguments $_
    if ($arguments.Named.ContainsKey('Name')) { $arguments.Named.Name } elseif ($arguments.Positional.Count) { $arguments.Positional[0] }
})
$dotSourced = @($commands | Where-Object { $_.InvocationOperator -eq 'Dot' -and $_.GetCommandName() -notmatch $helpKeywords }).Count -gt 0
if ($ast.ScriptRequirements) {
    foreach ($required in $ast.ScriptRequirements.RequiredModules) { if (-not (Get-Module -ListAvailable -Name $required.Name)) { $unverifiedImports = $true } }
}
$candidates = [ordered]@{}
foreach ($command in $commands) {
    $name = $command.GetCommandName()
    if (-not $name -or $name -notmatch '^[A-Za-z]+-[A-Za-z][A-Za-z0-9]*$' -or $functions -contains $name -or $aliases -contains $name) { continue }
    if (-not $candidates.Contains($name)) { $candidates[$name] = $command.Extent.StartLineNumber }
    if ($candidates.Count -ge 48) { break }
}
if ($candidates.Count) {
    $found = @(Get-Command -Name @($candidates.Keys) -ErrorAction SilentlyContinue | ForEach-Object { $_.Name })
    foreach ($name in @($candidates.Keys | Where-Object { $_ -notin $found })) {
        $line = $candidates[$name]
        $noun = ($name -split '-', 2)[1]
        if ($unverifiedImports -or $dotSourced -or $noun -cmatch $optionalNouns) {
            $notes.Add((T "Строка $line : команда $name не найдена локально — вероятно, она из модуля, которого здесь нет. Не проверялась." "Line $line : command $name was not found locally — it probably comes from a module that is not installed here. Not checked."))
        } else {
            $issues.Add((T "Строка $line : команды $name нет в Windows PowerShell на этом компьютере. Не придумывай командлеты: используй существующую команду (например, Get-CimInstance для сведений WMI) или объяви функцию в самом скрипте." "Line $line : command $name does not exist in Windows PowerShell on this computer. Do not invent cmdlets: use an existing command (for example Get-CimInstance for WMI data) or declare the function in the script itself."))
        }
    }
}

# --- [switch] parameters ------------------------------------------------------------------------
$help = $null
try { $help = $ast.GetHelpContent() } catch { }
foreach ($parameter in $ast.FindAll({ param($node) $node -is [Management.Automation.Language.ParameterAst] }, $true)) {
    $isSwitch = @($parameter.Attributes | Where-Object { $_ -is [Management.Automation.Language.TypeConstraintAst] -and $_.TypeName.FullName -match '^(switch|System\.Management\.Automation\.SwitchParameter)$' }).Count -gt 0
    if (-not $isSwitch) { continue }
    $name = $parameter.Name.VariablePath.UserPath
    $line = $parameter.Extent.StartLineNumber
    $default = $parameter.DefaultValue
    $defaultTrue = $default -is [Management.Automation.Language.VariableExpressionAst] -and $default.VariablePath.UserPath -eq 'true'
    $text = $null
    if ($help -and $help.Parameters -and $parameter.Parent.Parent -is [Management.Automation.Language.ScriptBlockAst] -and $parameter.Parent.Parent.Parent -eq $null) {
        $text = @($help.Parameters.GetEnumerator() | Where-Object { $_.Key -eq $name } | ForEach-Object { $_.Value }) -join "`n"
    }
    $promised = $text -and $text -match '(?i)(по\s+умолчанию|default)[^\r\n.]{0,40}?(\$?true\b|включ|enabled|\bда\b|\byes\b)'
    if ($defaultTrue -or $promised) {
        $issues.Add((T "Строка $line : -$name объявлен как [switch], а [switch] по умолчанию равен `$false$(if ($defaultTrue) { " (значение `$true — известная ошибка: выключить его можно только как -${name}:`$false)" } else { ', хотя справка обещает True' }). Если опция должна быть включена по умолчанию, используй [bool]`$$name = `$true или инвертированный [switch]`$Hide…/`$No…, и проверь, что без параметров скрипт что-то выводит." "Line $line : -$name is declared as [switch], and a [switch] is `$false by default$(if ($defaultTrue) { " (a `$true default is a known mistake: it can only be turned off as -${name}:`$false)" } else { ', although the help promises True' }). If the option should be on by default, use [bool]`$$name = `$true or an inverted [switch]`$Hide…/`$No…, and make sure the script prints something when run without parameters."))
    }
}

@{ Errors = @($issues.ToArray()); Notes = @($notes.ToArray()) } | ConvertTo-Json -Depth 4 -Compress
