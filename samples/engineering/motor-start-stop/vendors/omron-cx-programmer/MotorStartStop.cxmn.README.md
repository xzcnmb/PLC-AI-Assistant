# CX-Programmer mnemonic export — MotorStartStop

- Project: `motor-start-stop`
- Target: `omron-cx-programmer` / `CX-Programmer 9.x`
- Status: **Succeeded** — 0 error(s), 0 warning(s)
- Rungs: 1, instructions: 5
- Verification: `Generated` + `FormatChecked` (PLCmcp's own structural re-read). **Not imported, not compiled, not run.**

## Honest status

Offline generation only. No vendor IDE or PLC was available on the machine that produced this report; output has not been imported, compiled or run. 未验证：未导入、未编译、未实机验证。

The instruction names, area prefixes and operand order used here follow the documented CS/CJ mnemonic instruction set. The exact text has **never been pasted into CX-Programmer** on this machine, so treat the operand layout (especially constant prefixes and comment lines) as unverified until a human compares it with CX-Programmer's own program list.

## Artifacts

- `MotorStartStop.cxmn.txt` — mnemonic listing (instruction lines plus `//` comments).
- `MotorStartStop.cxmn.symbols.csv` — address → symbol/data type/comment table.

## Address model

| Area | Form | Bit addressable | Accepted range |
|---|---|---|---|
| CIO | `0.00` (option `Cx.AddressStyle=prefixed` writes `CIO 0.00`) | yes | 0–6143 |
| W | `W10.03` | yes | 0–511 |
| H | `H0.05` | yes | 0–511 |
| A | `A200.11` | yes | 0–959 |
| D | `D100` | no | 0–32767 |
| E | `E0_100` | no | bank 0–12, word 0–32767 |
| T | `T0000` | no (TC number) | 0–4095 |
| C | `C0000` | no (TC number) | 0–4095 |

These ceilings are the documented CS/CJ area extents, **not** per-CPU limits: a CP1 has less CIO than a CJ2 and only CX-Programmer or the PLC itself can tell. Nothing here checks the actual CPU model.

## Option keys read from the target

| Key | Values | Default | Meaning |
|---|---|---|---|
| `Cx.AddressStyle` | `bare` \| `prefixed` | `bare` | CIO rendered as `0.00` or `CIO 0.00` |
| `Cx.PresetForm` | `bcd` \| `decimal` | `bcd` | `#` or `&` prefix on the timer/counter PV |
| `Cx.EmitRungComments` | `true` \| `false` | `true` | write `//` comment lines |
| `Cx.EmitEnd` | `true` \| `false` | `true` | append `END` |
| `Cx.AlwaysOnAddress` | device address | unset | always-ON flag used for unconditional rungs |

## Auto-allocation pools

Variables without an address hint are allocated deterministically:

- BOOL inputs → CIO bits from `0.00`
- BOOL outputs → CIO bits from `100.00`
- other BOOL → W bits from `W0.00`
- INT/other words → D words from `D0` (one word per variable; no data-type sizing claim)
- timer instances → T numbers from `T0000`
- counter instances → C numbers from `C0000`

Declared addresses always win; a clash or an unparsable hint is reported as `CX-MN-103` / `CX-MN-105`.

## Symbols

3 symbol(s): 0 from declared addresses, 3 auto-allocated.

## Diagnostics of this run

None.
