# Builds a small C++/CLI class library (net11.0, x64, Debug) and a C# program that uses it. Installs and downloads nothing.
param([string]$Out = "$PWD\cppcli-sample")
$ErrorActionPreference = 'Stop'
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
$vs = & $vswhere -latest -prerelease -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
$msbuild = "$vs\MSBuild\Current\Bin\MSBuild.exe"
New-Item -ItemType Directory "$Out\Lib", "$Out\App", "$Out\none" -Force | Out-Null
Set-Content "$Out\Lib\Lib.h" @'
#pragma once
using namespace System;
using namespace System::Collections::Generic;

namespace Sample {
	public value struct Point { int X; int Y; };

	public ref class Counter {
		int total;
		String^ name;
	public:
		Counter(String^ name);
		property int Total { int get() { return total; } }
		int Add(int value);
		int Sum(List<int>^ values);
		int Native(int value);
		Point Move(Point from, int by);
		int Fail(int divisor);
	};
}
'@
Set-Content "$Out\Lib\Lib.cpp" @'
#include "Lib.h"
#include <string>

#pragma managed(push, off)
static int native_square(int value)
{
	int result = value * value;
	return result;
}
#pragma managed(pop)

namespace Sample {
	Counter::Counter(String^ name)
	{
		this->name = name;
		total = 0;
	}

	int Counter::Add(int value)
	{
		int before = total;
		total = before + value;
		String^ text = String::Format("{0}: {1}", name, total);
		Console::WriteLine(text);
		return total;
	}

	int Counter::Sum(List<int>^ values)
	{
		int sum = 0;
		for each (int value in values)
		{
			int doubled = value * 2;
			sum += doubled;
		}
		{
			String^ inner = "inner";
			sum += inner->Length;
		}
		return sum;
	}

	int Counter::Native(int value)
	{
		std::string text = "native";
		int square = native_square(value);
		return square + (int)text.size();
	}

	Point Counter::Move(Point from, int by)
	{
		Point result;
		result.X = from.X + by;
		result.Y = from.Y + by;
		return result;
	}

	int Counter::Fail(int divisor)
	{
		try
		{
			return total / divisor;
		}
		catch (DivideByZeroException^ error)
		{
			Console::WriteLine(error->Message);
			return -1;
		}
	}
}
'@
Set-Content "$Out\Lib\Lib.vcxproj" @'
<Project DefaultTargets="Build" xmlns="http://schemas.microsoft.com/developer/msbuild/2003">
  <ItemGroup Label="ProjectConfigurations">
    <ProjectConfiguration Include="Debug|x64"><Configuration>Debug</Configuration><Platform>x64</Platform></ProjectConfiguration>
  </ItemGroup>
  <PropertyGroup Label="Globals">
    <ProjectGuid>{7F0E5B52-3C0E-4B0B-8E3B-0E6D0C9A1F22}</ProjectGuid>
    <Keyword>NetCoreCProj</Keyword>
    <TargetFramework>net11.0</TargetFramework>
    <WindowsTargetPlatformVersion>10.0</WindowsTargetPlatformVersion>
  </PropertyGroup>
  <Import Project="$(VCTargetsPath)\Microsoft.Cpp.Default.props" />
  <PropertyGroup Label="Configuration">
    <ConfigurationType>DynamicLibrary</ConfigurationType>
    <UseDebugLibraries>true</UseDebugLibraries>
    <PlatformToolset>$(DefaultPlatformToolset)</PlatformToolset>
    <CLRSupport>NetCore</CLRSupport>
    <CharacterSet>Unicode</CharacterSet>
  </PropertyGroup>
  <Import Project="$(VCTargetsPath)\Microsoft.Cpp.props" />
  <ItemGroup><ClInclude Include="Lib.h" /><ClCompile Include="Lib.cpp" /></ItemGroup>
  <Import Project="$(VCTargetsPath)\Microsoft.Cpp.targets" />
</Project>
'@
& $msbuild "$Out\Lib\Lib.vcxproj" -restore "-p:RestoreSources=$Out\none" -nologo -v:m -nr:false -p:Configuration=Debug -p:Platform=x64
if ($LASTEXITCODE) { throw 'the library did not build' }
Set-Content "$Out\App\App.csproj" @'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net11.0</TargetFramework><PlatformTarget>x64</PlatformTarget><UseAppHost>false</UseAppHost></PropertyGroup>
  <ItemGroup><Reference Include="..\Lib\x64\Debug\Lib.dll" /></ItemGroup>
  <ItemGroup><None Include="..\Lib\x64\Debug\Ijwhost.dll" CopyToOutputDirectory="PreserveNewest" /></ItemGroup>
</Project>
'@
Set-Content "$Out\App\Program.cs" @'
using System.Collections.Generic;
using Sample;

var counter = new Counter("counter");
counter.Add(3);
counter.Sum(new List<int> { 1, 2, 3 });
counter.Native(5);
counter.Move(new Point { X = 1, Y = 2 }, 10);
counter.Fail(0);
System.Console.WriteLine("done");
'@
& dotnet build "$Out\App\App.csproj" -c Debug --nologo -v:m "-p:RestoreSources=$Out\none"
if ($LASTEXITCODE) { throw 'the program did not build' }
& dotnet "$Out\App\bin\Debug\net11.0\App.dll"
Get-ChildItem "$Out\App\bin\Debug\net11.0", "$Out\Lib\x64\Debug" -File | Select-Object Name, Length, Directory
