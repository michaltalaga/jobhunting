# Builds and starts the server with the dashboard: http://localhost:5317. Ctrl+C stops it.
# Works from any folder. Arguments go to the server, e.g. .\run.ps1 --urls http://localhost:5400
dotnet run --project "$PSScriptRoot/src/Server" -- @args
exit $LASTEXITCODE
