@echo off
call "D:\BuildTools\VC\Auxiliary\Build\vcvars64.bat" >nul
set SDK=H:\Easy4K\Tools\FSR31\sdk\Kits\FidelityFX
cl /nologo /std:c++17 /EHsc /O2 /MD /utf-8 /D_WINDOWS ^
  /I "%SDK%\api\include" ^
  /I "%SDK%\api\include\dx12" ^
  /I "%SDK%\upscalers\include" ^
  /I "%SDK%\framegeneration\include" ^
  /I "%SDK%\framegeneration\include\dx12" ^
  "%~dp0main.cpp" ^
  /link /LIBPATH:"%SDK%\signedbin" amd_fidelityfx_loader_dx12.lib ^
  /OUT:"H:\Easy4K\Tools\FSR31\Fsr3Upscaler.exe"

