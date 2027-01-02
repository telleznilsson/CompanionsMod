@echo off
setlocal EnableExtensions
cd /d "%~dp0"

set "VS_DIR=%VINTAGESTORY_PATH%"
set "INSTALL=0"

if not "%~1"=="" (
    if /I "%~1"=="/install" (
        set "INSTALL=1"
    ) else (
        set "VS_DIR=%~1"
    )
)
if /I "%~2"=="/install" set "INSTALL=1"
if not defined VS_DIR set "VS_DIR=%APPDATA%\Vintagestory"

if not exist "%VS_DIR%\VintagestoryAPI.dll" (
    echo ERROR: No se encontro VintagestoryAPI.dll en:
    echo   "%VS_DIR%"
    echo Define VINTAGESTORY_PATH o pasa la ruta como primer argumento.
    pause
    exit /b 1
)
if not exist "%VS_DIR%\Lib\0Harmony.dll" (
    echo ERROR: No se encontro 0Harmony.dll en:
    echo   "%VS_DIR%\Lib"
    echo Esta versión utiliza Harmony para compatibilidad genérica de asientos de pasajero y animaciones de montura.
    pause
    exit /b 1
)
if not exist "%VS_DIR%\Mods\VSSurvivalMod.dll" (
    echo ERROR: No se encontro VSSurvivalMod.dll en "%VS_DIR%\Mods".
    pause
    exit /b 1
)
if not exist "%VS_DIR%\Mods\VSEssentials.dll" (
    echo ERROR: No se encontro VSEssentials.dll en "%VS_DIR%\Mods".
    pause
    exit /b 1
)
for %%L in (cairo-sharp.dll protobuf-net.dll Newtonsoft.Json.dll) do (
    if not exist "%VS_DIR%\Lib\%%L" (
        echo ERROR: No se encontro "%%L" en "%VS_DIR%\Lib".
        pause
        exit /b 1
    )
)

where dotnet >nul 2>&1
if errorlevel 1 (
    echo ERROR: No se encontro el comando dotnet. Instala el SDK de .NET 10.
    pause
    exit /b 1
)

echo ==== CompanionsMod 0.13.2-Dev5 / Recovery Safety + Performance Fix1 CompileFix1 / Boat Passenger + Navigation Fix1 / Original Phrase Behavior + Boat Dialogue / Boat Dismount Fix1 / Gear Condition Notices1 ====
echo VintageStory: "%VS_DIR%"
dotnet build "CompanionsMod.csproj" -c Release -p:VSPath="%VS_DIR%"
if errorlevel 1 (
    echo.
    echo *** ERROR de compilacion. No se ha instalado nada. ***
    pause
    exit /b 1
)

set "PACKAGE=companionsmod_0.13.2-Dev5_RecoverySafetyPerformanceFix1_CompileFix1_BoatPassengerNavigationFix1_BoatPassengerDismountFix1_PhraseRestore_BoatDialogue1_GearConditionNotice1.zip"
set "MODS_CLIENT=%APPDATA%\Vintagestory\Mods"
set "MODS_DATA=%APPDATA%\VintagestoryData\Mods"
set "BACKUP=%APPDATA%\VintagestoryData\Mods_Backup\CompanionsMod"
set "BACKUP_CLIENT=%BACKUP%\ClientMods"
set "BACKUP_DATA=%BACKUP%\DataMods"
if not exist "%PACKAGE%" (
    echo ERROR: La compilacion termino pero no se encontro "%PACKAGE%".
    pause
    exit /b 1
)
echo.
echo ZIP generado: "%CD%\%PACKAGE%"

if "%INSTALL%"=="1" (
    if not exist "%MODS_CLIENT%" mkdir "%MODS_CLIENT%"
    if not exist "%MODS_DATA%" mkdir "%MODS_DATA%"
    if not exist "%BACKUP_CLIENT%" mkdir "%BACKUP_CLIENT%"
    if not exist "%BACKUP_DATA%" mkdir "%BACKUP_DATA%"

    rem Vintage Story busca mods en las dos carpetas. Retirar todas las copias
    rem antiguas del mismo modid en ambas ubicaciones evita cargar una versión vieja.
    for %%F in ("%MODS_CLIENT%\companionsmod_*.zip") do (
        if exist "%%~fF" (
            move /Y "%%~fF" "%BACKUP_CLIENT%\" >nul
            if errorlevel 1 (
                echo ERROR: No se pudo respaldar "%%~nxF" desde la carpeta Mods del cliente.
                pause
                exit /b 1
            )
        )
    )
    for %%F in ("%MODS_DATA%\companionsmod_*.zip") do (
        if exist "%%~fF" (
            move /Y "%%~fF" "%BACKUP_DATA%\" >nul
            if errorlevel 1 (
                echo ERROR: No se pudo respaldar "%%~nxF" desde la carpeta Mods de datos.
                pause
                exit /b 1
            )
        )
    )
    copy /Y "%PACKAGE%" "%MODS_DATA%\%PACKAGE%" >nul
    if errorlevel 1 (
        echo ERROR: No se pudo copiar el ZIP a Mods.
        pause
        exit /b 1
    )
    echo Instalado en: "%MODS_DATA%"
    echo Se retiraron las copias anteriores de ambas carpetas y se guardaron separadas en:
    echo   "%BACKUP_CLIENT%"
    echo   "%BACKUP_DATA%"
) else (
    echo Para instalar y guardar primero los ZIP previos en una carpeta de respaldo:
    echo   build.cmd "%VS_DIR%" /install
)

echo.
echo ==== Finalizado ====
pause
