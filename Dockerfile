FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY src/ src/
RUN dotnet publish src/KassettenWechsler.Linkfire.fsproj -c Release -o /app

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS runtime
RUN apt-get update \
 && apt-get install -y --no-install-recommends \
      fonts-liberation libasound2t64 libatk-bridge2.0-0 libatk1.0-0 libatspi2.0-0 \
      libcairo2 libcups2 libdbus-1-3 libdrm2 libgbm1 libglib2.0-0 libnspr4 libnss3 \
      libpango-1.0-0 libx11-6 libxcb1 libxcomposite1 libxdamage1 libxext6 libxfixes3 \
      libxkbcommon0 libxrandr2 \
 && rm -rf /var/lib/apt/lists/*
RUN useradd --create-home --uid 10001 linkfire \
 && mkdir /ms-playwright \
 && chown linkfire /ms-playwright
ENV PLAYWRIGHT_BROWSERS_PATH=/ms-playwright
WORKDIR /app
COPY --from=build /app .
COPY config/ config/
USER linkfire
ENTRYPOINT ["dotnet", "KassettenWechsler.Linkfire.dll"]
