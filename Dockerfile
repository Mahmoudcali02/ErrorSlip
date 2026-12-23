FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
COPY Directory.Build.props Directory.Build.targets README.md ./
COPY src/ src/
RUN dotnet publish src/ErrorSlip -c Release -o /app

FROM mcr.microsoft.com/dotnet/runtime:8.0
RUN apt-get update && apt-get install -y --no-install-recommends git && rm -rf /var/lib/apt/lists/* \
    && git config --system --add safe.directory /repo
COPY --from=build /app /app
WORKDIR /repo
ENTRYPOINT ["dotnet", "/app/errorslip.dll"]
