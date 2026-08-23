# AI Orchestration Windows App

Windows 11 x64上で動作する、C#/.NET 10 + WinUI 3構成のローカルAIオーケストレーションアプリです。

## Prerequisites

- Visual Studio 2026 with WinUI application development workload
- .NET SDK 10.0.400
- Windows 11 x64

SDK、Windows App SDK、Windows SDK Build Tools、テストパッケージのバージョンは、`global.json`と`Directory.Packages.props`で固定しています。

## Solution structure

```text
src/
├── AiOrchestration.Domain
├── AiOrchestration.Application
├── AiOrchestration.Contracts
├── AiOrchestration.Client
├── AiOrchestration.Infrastructure.Persistence
├── AiOrchestration.Infrastructure.Models
├── AiOrchestration.Infrastructure.Tools
├── AiOrchestration.Infrastructure.Rag
├── AiOrchestration.Infrastructure.Telemetry
├── AiOrchestration.Host
├── AiOrchestration.Orchestrator.Worker
├── AiOrchestration.Tool.Worker
├── AiOrchestration.Desktop
└── AiOrchestration.Cli
tests/
├── AiOrchestration.Domain.Tests
├── AiOrchestration.Application.Tests
├── AiOrchestration.Contract.Tests
├── AiOrchestration.Integration.Tests
├── AiOrchestration.Security.Tests
└── AiOrchestration.Desktop.Tests
```

主な依存方向は次のとおりです。

```text
Desktop / CLI -> Client -> Contracts
Host / Workers -> Application -> Domain
Infrastructure.* -> Application
```

`Desktop`と`Cli`から、Persistence、Model Runtime、Tool実装を直接参照しないでください。

## Build and test

```powershell
dotnet restore .\AIOrchestrationWindowsApp.slnx
dotnet build .\AIOrchestrationWindowsApp.slnx --configuration Debug --no-restore
dotnet test .\AIOrchestrationWindowsApp.slnx --configuration Debug --no-build --no-restore
```

`AiOrchestration.Desktop.Tests`は通常のテストランナーで実行できるUIランタイム非依存テスト用です。パッケージ化されたWinUI画面の自動操作テストは、実装段階で別のテストプロジェクトとして追加します。
