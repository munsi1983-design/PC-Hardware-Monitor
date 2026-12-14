# PC Hardware Monitor

Windows-Hardware-Monitor für CPU, GPU, RAM, Laufwerke und Peripherie.

## Aktueller Stand

- Version: 3.20
- Zielplattform: Windows x64
- Framework: .NET 8 (WPF)
- SEENDA KMG500: direkte HID-Abfrage und Spannungsberechnung; 3.740 mV entsprechen 33 %.
- Die Ladezustandserkennung wird unverändert behandelt.

## Build

`build.bat` unter Windows starten. Voraussetzung ist das .NET 8 SDK.

## Updates

Die automatische Updatefunktion wird in einer folgenden Version ergänzt. Dieses Repository enthält zunächst den Quellcode-Stand 3.20.
