FROM mcr.microsoft.com/dotnet/sdk:10.0-alpine AS build
WORKDIR /src
COPY Custodia.Relay.csproj ./
RUN dotnet restore
COPY Program.cs ./
COPY assets ./assets
RUN dotnet publish -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0-alpine
RUN addgroup -S appgroup && adduser -S appuser -G appgroup
WORKDIR /app
COPY --from=build /app .
USER appuser
ENV PORT=8787
ENV ASPNETCORE_HTTP_PORTS=8787
EXPOSE 8787
ENTRYPOINT ["dotnet", "Custodia.Relay.dll"]
