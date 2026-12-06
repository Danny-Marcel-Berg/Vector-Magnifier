# Vector-Magnifier (`ZoomHost`)

Eine GPU-beschleunigte Windows-Bildschirmlupe (C# / .NET 8 WPF + Direct3D 11 / HLSL) mit Vektor-Kantenglättung (`EdgeSmoothing.hlsl`) für gestochen scharfe Schrift, Farb-/Helligkeitsumkehr und optionaler portabler NVDA-Sprachausgabe.

---

## 1. Benötigte Software & Systemvoraussetzungen

### Systemvoraussetzungen
- **Betriebssystem:** Windows 10 oder Windows 11 (**64-Bit / x64**)
- **Grafikkarte:** Direct3D 11-fähige GPU (Feature Level 11.0, z. B. AMD, NVIDIA oder Intel)

### Was muss installiert sein?

#### Fall A: Du hast den Quellcode als ZIP von GitHub heruntergeladen
- **Pflicht:**
  - **[.NET 8.0 SDK (Windows x64)](https://dotnet.microsoft.com/download/dotnet/8.0)**  
    *(Enthält Compiler, .NET Desktop Runtime und WPF. Beim allerersten Build lädt `dotnet` automatisch die benötigten `Vortice.*`-NuGet-Pakete herunter — dafür ist beim ersten Start eine Internetverbindung nötig.)*
- **Optional (nur falls gewünscht):**
  - **Visual Studio 2022** *(nur nötig, wenn du den Code bearbeiten oder direkt aus der IDE starten möchtest — für den normalen Start über `start.bat` wird Visual Studio **nicht** benötigt)*:
    - Workload: **„.NET-Desktopentwicklung“**
    - Workload **„Desktopentwicklung mit C++“** ist **nicht** erforderlich, solange du nur `ZoomHost` baust (die C++-Projekte `HookInjector` und `ZoomHook64` in `VectorMagnifier.sln` werden zur Laufzeit nicht verwendet).
  - **[NVDA (NonVisual Desktop Access)](https://www.nvaccess.org/download/)** *(nur nötig, wenn du die eingebaute Sprachausgabe nutzen oder mit `Prepare-PortableUsb.ps1` ein portables USB-Paket inkl. NVDA erstellen willst)*.

#### Fall B: Du nutzt ein bereits fertiges `self-contained` Paket (z. B. USB-Stick / `Release-Updated`)
- **Keine zusätzliche Installation nötig** (weder .NET 8 noch Visual Studio). Alle Laufzeitdateien sind enthalten — einfach `ZoomHost.exe` direkt starten.

---

## 2. Anleitung: Nach dem ZIP-Download von GitHub starten

### Schritt 1: ZIP-Ordner vollständig entpacken
1. Rechtsklick auf die heruntergeladene `.zip`-Datei (z. B. `Vector-Magnifier-main.zip`).
2. **„Alle extrahieren...“** wählen und in einen normalen Ordner entpacken, z. B. `C:\Tools\Vector-Magnifier` *(nicht direkt aus der offenen ZIP-Datei starten)*.
3. Optional gegen Windows-Download-Blockierung (falls PowerShell-Skripte genutzt werden):  
   In PowerShell im entpackten Ordner ausführen:
   ```powershell
   Get-ChildItem -Recurse | Unblock-File
   ```

### Schritt 2: Programm bauen und starten (3 Möglichkeiten)

#### Option 1 (Empfohlen & am einfachsten): Per `start.bat`
1. Im entpackten Hauptordner auf **`start.bat`** doppelklicken.
2. `start.bat` prüft automatisch, ob das **.NET 8 SDK** vorhanden ist (`dotnet` im `PATH` oder unter `%USERPROFILE%\.dotnet\dotnet.exe`).
3. Das Skript baut `ZoomHost\ZoomHost.csproj` in der Konfiguration **`Release | x64`** und startet anschließend automatisch:
   ```text
   ZoomHost\bin\x64\Release\net8.0-windows\win-x64\ZoomHost.exe
   ```

#### Option 2: Manuell über Terminal / PowerShell
Im entpackten Hauptordner ausführen:
```powershell
dotnet build ZoomHost\ZoomHost.csproj -c Release -p:Platform=x64
```
Danach starten:
```powershell
.\ZoomHost\bin\x64\Release\net8.0-windows\win-x64\ZoomHost.exe
```

#### Option 3: Über Visual Studio 2022
1. **`VectorMagnifier.sln`** in Visual Studio 2022 öffnen.
2. Oben in der Symbolleiste als Konfiguration **`Release`** (oder `Debug`) und als Plattform **`x64`** auswählen.
3. Im Projektmappen-Explorer sicherstellen, dass **`ZoomHost`** als Startprojekt festgelegt ist (Rechtsklick auf `ZoomHost` → *Als Startprojekt festlegen*).
4. Mit **F5** (oder `Strg + F5`) starten.  
   *(Hinweis: Falls das C++-Toolset nicht installiert ist, die C++-Projekte `HookInjector` / `ZoomHook64` einfach ignorieren oder entladen und nur `ZoomHost` bauen.)*

---

## 3. Portables Paket für USB-Stick erstellen (inkl. NVDA)

Wenn du `ZoomHost` zusammen mit **NVDA** auf einem USB-Stick mitnehmen möchtest (ohne dass auf dem Ziel-PC .NET 8 oder NVDA installiert sein muss):

1. Voraussetzung auf dem Build-PC: **.NET 8.0 SDK** und installiertes **NVDA** (Standardpfad `C:\Program Files\NVDA`, alternativ per `-NvdaSourceDir` angeben).
2. PowerShell im Hauptordner öffnen und ausführen:
   ```powershell
   powershell -ExecutionPolicy Bypass -File .\Prepare-PortableUsb.ps1
   ```
   Oder direkt auf einen USB-Stick (z. B. Laufwerk `F:`):
   ```powershell
   powershell -ExecutionPolicy Bypass -File .\Prepare-PortableUsb.ps1 -TargetDir "F:\ZoomHost"
   ```
3. **Was `Prepare-PortableUsb.ps1` automatisch erledigt:**
   - Veröffentlicht `ZoomHost` eigenständig (`--self-contained true`, `win-x64`).
   - Kopiert NVDA in den Unterordner `NVDA\` und nutzt `nvda_noUIAccess.exe` als `nvda.exe` (funktioniert auf USB-Sticks ohne Adminrechte/Signatur).
   - Übernimmt optional deine lokalen NVDA-Einstellungen nach `NVDA\userConfig` (mit `-SkipUserConfig` abschaltbar).
   - Erstellt `portable.txt` (und übernimmt ggf. `settings.json`), sodass alle Einstellungen direkt im Programmordner gespeichert werden.

---

## 4. Optional: UIAccess-Installation (Startmenü, Taskleiste & Admin-Fenster)

Ohne UIAccess kann Windows Sicherheits-/Systemoberflächen (Startmenü, Windows-Suche, Taskleiste, UAC-/Admin-Fenster) vor der Lupe schützen.  
Mit dem beiliegenden Installationsskript wird `ZoomHost` lokal signiert und unter `C:\Program Files\ZoomHost` mit `uiAccess="true"` installiert:

```powershell
powershell -ExecutionPolicy Bypass -File .\Install-UiAccess.ps1
```
*(Fordert einmalig Administratorrechte per UAC an und legt eine Desktop-Verknüpfung an. Deinstallation jederzeit mit `-Uninstall` möglich; portable USB-Builds bleiben unberührt.)*

---

## 5. Tastenkürzel & Bedienung

| Tastenkürzel | Funktion |
| :--- | :--- |
| `Alt + Plus` / `Strg + <` | Heranzoomen |
| `Alt + Minus` / `Strg + Umschalt + <` | Herauszoomen |
| `Umschalt + Mausrad` | Stufenlos zoomen |
| `Alt + 0` | Zoom auf `1.0x` zurücksetzen |
| `Strg + Alt + I` | Invertiert-Modus an/aus |
| `Strg + Alt + H` | Helligkeit umkehren (Farben behalten) |
| `Strg + Alt + S` | NVDA-Sprachausgabe an/aus |
| `Alt + Esc` | `ZoomHost` beenden |

Weitere Optionen (Schärfe/Kantenglättung, Text-Gamma, Farbmodi, Zoomstufen, NVDA-Schalter) lassen sich jederzeit direkt im **Einstellungs-Panel** von `ZoomHost` anpassen.

---

## 6. Fehlerbehebung

- **`.NET 8 SDK nicht gefunden`:**  
  Stelle sicher, dass das **.NET 8.0 SDK (x64)** (nicht nur die Runtime) installiert ist, und starte danach Eingabeaufforderung/`start.bat` neu. Prüfung im Terminal: `dotnet --list-sdks` (sollte `8.0.x` anzeigen).
- **Erster Build bricht ohne Internet ab:**  
  Beim ersten Build werden NuGet-Pakete (`Vortice.Direct3D11`, `Vortice.Direct2D1`, `Vortice.D3DCompiler`, `Vortice.DXGI`) geladen. Danach funktioniert der Build auch offline.
- **PowerShell blockiert `.ps1`-Skripte:**  
  Skripte mit `-ExecutionPolicy Bypass` starten (wie in den Beispielen oben) oder einmalig `Get-ChildItem -Recurse | Unblock-File` im Ordner ausführen.
- **Schwarzer Bildschirm oder kein Zoom in Admin-Fenstern:**  
  Für Admin-Fenster/Startmenü die UIAccess-Variante über `Install-UiAccess.ps1` installieren.
