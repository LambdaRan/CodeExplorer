@echo off
setlocal enabledelayedexpansion

:: build-all.bat - Compile tree-sitter core + grammars for Windows (MSVC)
:: Run from build/ directory. Output goes to ../out/win-x64/

set "SCRIPT_DIR=%~dp0"
set "OUT_DIR=%SCRIPT_DIR%..\out\win-x64"
set "SUB_DIR=%SCRIPT_DIR%..\submodule"

if not exist "%OUT_DIR%" mkdir "%OUT_DIR%"

:: --- Detect MSVC compiler ---
set "CL_EXE="
for %%e in (cl.exe) do set "CL_EXE=%%~$PATH:e"
if defined CL_EXE goto :found_cl

:: Try vcvarsall.bat locations
for %%v in (
    "C:\Program Files\Microsoft Visual Studio\2022\Community\VC\Auxiliary\Build\vcvarsall.bat"
    "C:\Program Files\Microsoft Visual Studio\2022\Professional\VC\Auxiliary\Build\vcvarsall.bat"
    "C:\Program Files\Microsoft Visual Studio\2022\Enterprise\VC\Auxiliary\Build\vcvarsall.bat"
    "C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools\VC\Auxiliary\Build\vcvarsall.bat"
    "C:\Program Files\Microsoft Visual Studio\2019\Community\VC\Auxiliary\Build\vcvarsall.bat"
    "C:\Program Files\Microsoft Visual Studio\2019\Professional\VC\Auxiliary\Build\vcvarsall.bat"
    "C:\Program Files\Microsoft Visual Studio\2019\Enterprise\VC\Auxiliary\Build\vcvarsall.bat"
) do (
    if exist %%v (
        call %%v x64
        goto :found_cl
    )
)

echo ERROR: Cannot find MSVC compiler (cl.exe or vcvarsall.bat)
echo Please run from a Visual Studio Developer Command Prompt.
exit /b 1

:found_cl

echo [build-all.bat] Compiler: cl.exe
echo [build-all.bat] Output:   %OUT_DIR%
echo.

:: --- Include paths ---
:: tree-sitter public headers (tree_sitter/api.h) and internal headers (tree_sitter/parser.h)
set "TS_INCLUDE=%SUB_DIR%\tree-sitter\lib\include"
set "TS_SRC_INCLUDE=%SUB_DIR%\tree-sitter\lib\src"

:: --- Build core tree-sitter ---
echo [1/10] Building tree-sitter core...
set "CORE_SRC=%SUB_DIR%\tree-sitter\lib\src"
cl /nologo /O2 /LD /std:c11 /utf-8 /I"%TS_INCLUDE%" /I"%TS_SRC_INCLUDE%" /Fe:"%OUT_DIR%\tree-sitter.dll" "%CORE_SRC%\lib.c" user32.lib
if errorlevel 1 exit /b 1

:: --- Build grammars ---
:: Each grammar: tree-sitter-<name> in submodule/
:: Compile src/parser.c (+ src/scanner.c if exists) into tree-sitter-<name>.dll

set "COUNT=1"
for /d %%G in ("%SUB_DIR%\tree-sitter-*") do (
    set "NAME=%%~nG"
    set /a COUNT+=1

    :: --- Special case: tree-sitter-typescript ---
    :: Its repo has typescript/src/ and tsx/src/ subdirectories,
    :: each with parser.c + scanner.c. Both must be compiled into
    :: a single tree-sitter-typescript.dll that exports both
    :: tree_sitter_typescript and tree_sitter_tsx.
    if "!NAME!"=="tree-sitter-typescript" (
        echo [!COUNT!/11] Building tree-sitter-typescript ^(typescript + tsx^)...
        set "TS_SRC=%%G\typescript\src\parser.c %%G\typescript\src\scanner.c %%G\tsx\src\parser.c %%G\tsx\src\scanner.c"
        cl /nologo /O2 /LD /std:c11 /utf-8 /I"%TS_SRC_INCLUDE%" /I"%%G\typescript\src" /I"%%G\tsx\src" /Fe:"%OUT_DIR%\tree-sitter-typescript.dll" !TS_SRC! user32.lib
        if errorlevel 1 exit /b 1
    ) else (
        set "PARSER=%%G\src\parser.c"
        set "SCANNER=%%G\src\scanner.c"
        set "SRC_FILES=!PARSER!"
        if exist "!SCANNER!" set "SRC_FILES=!SRC_FILES! !SCANNER!"

        echo [!COUNT!/11] Building %%~nG...
        cl /nologo /O2 /LD /std:c11 /utf-8 /I"%TS_SRC_INCLUDE%" /Fe:"%OUT_DIR%\%%~nG.dll" !SRC_FILES! user32.lib
        if errorlevel 1 exit /b 1
    )
)

echo.
echo [build-all.bat] Done. DLLs in %OUT_DIR%
endlocal
