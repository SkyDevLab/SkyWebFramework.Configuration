# Contributing to SkyWebFramework.Configuration

Thank you for your interest in contributing to **SkyWebFramework.Configuration**!

## Getting Started

1. Fork the repository and create a feature branch from main (or master).
2. Ensure you have the .NET 8.0 / 9.0 SDK installed.
3. Build and run all tests locally before opening a pull request:

`ash
dotnet restore
dotnet build -c Release --no-restore
dotnet test -c Release --no-build
`

## Pull Request Guidelines

- Keep changes focused and well-tested.
- Add or update unit tests for any bug fixes or new features.
- Ensure there are no new compiler warnings.
- Follow existing code style and XML documentation conventions.