# Bring the Printer

Take a 3D printer home. Break a bunker printer for parts, take its laptop, rebuild both at your base from the blueprint book and power them with a solar panel.

![Rebuilt 3D printer with a finished print, powered by a solar panel](screenshots/01-hero.png)

Single player and multiplayer (every player needs the mod). Requires [RedLoader](https://github.com/ToniMacaroni/RedLoader) 0.8.6.

## Features

- Bunker 3D printers break when you hit them and drop **3D Printer Parts**.
- Hit a bunker laptop to knock it loose and pick it up as a **Printer Laptop**.
- A new blueprint book page with the **3D Printer** and the **Printer Laptop**. Place them and add the materials like any other blueprint.
- Both are electric structures, like lamps. Wire each printer to the laptop and to a solar panel.
- Without power they are off: dark screens, no interaction, and a running print pauses until power comes back.
- The rebuilt printer is a real game printer: refill it with resin, pick a blueprint on the laptop, print.
- Rebuilt printers, laptops, resin, running print jobs, dropped items and unfinished blueprints are kept in your save. A print resumes when power is back.
- Bunker printers work as before, without power, and come back so you can always get more parts.

## Tutorial

1. **Find a bunker printer.** Entertainment, Residential, Bunker A or Bunker B.
2. **Take the laptop.** Hit the laptop once. It drops as a **Printer Laptop** you can pick up. It can't be taken while it is printing.
3. **Break the printer.** Hit it until it breaks (three axe hits) and pick up the **3D Printer Parts**.

   ![Inventory with the 3D Printer Parts and the Printer Laptop](screenshots/02-inventory.jpg)

4. **Place the blueprints.** Open the blueprint book on the **3D Printer** page and place the printer and the laptop.

   ![Blueprint book page](screenshots/03-book-page.png)

5. **Add the materials** with **E**, like any other blueprint:

   | Structure | Materials |
   |---|---|
   | 3D Printer | 3D Printer Parts x1, Circuit Board x2, Wire x4, Duct Tape x2 |
   | Printer Laptop | Printer Laptop x1 |

   ![Blueprint half built](screenshots/06-blueprint-progress.jpg)

6. **Wire it up.** With the wire tool, connect the laptop to the printer and the printer to a solar panel.

   ![Unpowered printer and laptop](screenshots/10-unpowered.png)

7. **Refill and print.** Once powered, the laptop links to every printer wired straight to it. Refill the printer with resin and print.

   ![Printing](screenshots/11-printing.png)

## Good to know

- Only one laptop per network. If two laptops are wired to each other or to the same printer, the interference cuts the connection of both until you remove one wire.
- A solar panel gives no power at night. Add a battery to keep printing after sunset.
- One laptop can run several printers. Wire each printer to the laptop on its own wire: a printer wired only to another printer is not linked. Start a print and every free printer with enough resin prints it too. Looking at the laptop, press **R** to see the next printer (a click sounds at the selected one).
- Destroy a rebuilt printer or laptop like any structure. It drops its 3D Printer Parts or Printer Laptop so you can move it.
- Wires are saved by the game like any other wire.
- A bunker printer comes back when you are more than 60 m away from it.

## Multiplayer

Works in multiplayer. Every player needs the mod installed.

- Rebuilt printers and laptops are real network objects. Resin, print progress, pause and the laptop link use the game's own printer sync.
- The host decides when a bunker printer breaks and drops its parts. It comes back once no player is within 60 m. Other players see the same state.
- Everything is saved in the host's save game.

## Console commands (F1)

- `spawnprinter` puts a printer and a laptop in front of you (single player or host).
- `breakprinter` breaks the bunker printer you are looking at.

## Building

Requires the .NET 6 SDK and the game with RedLoader installed, since the project references the game's assemblies.

```
dotnet build -c Release
```

The project expects the game in the default Steam folder. If yours is elsewhere, pass it with `-p:GameDir="<path to Sons Of The Forest>"` or set `GameDir` in a `BringThePrinter.csproj.user` file. Every build also copies the mod into the game's `Mods` folder; add `-p:DisableCopyToGame=True` to skip that. A Release build also writes a ready-to-install zip to `ReleaseBuild/`.

## License

MIT. See [LICENSE](LICENSE).
