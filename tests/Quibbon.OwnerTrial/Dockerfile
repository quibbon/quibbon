# Only for trying the approval page with a phone. Everything it sends is inside the program, so the container can be read-only.
#   docker build -t quibbon-owner-trial -f tests/Quibbon.OwnerTrial/Dockerfile .
FROM mcr.microsoft.com/dotnet/sdk:10.0-alpine AS build
WORKDIR /source
COPY Directory.Build.props .editorconfig ./
COPY approve approve
COPY src/Quibbon.Core src/Quibbon.Core
COPY tests/Quibbon.OwnerTrial tests/Quibbon.OwnerTrial
RUN rm -rf src/Quibbon.Core/bin src/Quibbon.Core/obj tests/Quibbon.OwnerTrial/bin tests/Quibbon.OwnerTrial/obj && dotnet publish tests/Quibbon.OwnerTrial -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0-alpine
COPY --from=build /app /app
USER app
ENV DOTNET_EnableDiagnostics=0
EXPOSE 8080
ENTRYPOINT ["dotnet", "/app/Quibbon.OwnerTrial.dll"]
