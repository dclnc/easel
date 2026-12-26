---
name: verify
description: Build Easel, run every check, and look at the real window. Use after changing anything under src/Easel, before saying a change works, and whenever asked to verify, test or check the app.
---

# Verify Easel

Passing checks don't prove the window looks right. They catch cut-off text in most dialogs, but not controls that overlap, sit out of line or are hard to read, so step 2 matters as much as step 1.

## 1. Run the checks

From the project's root folder:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .claude\skills\verify\check.ps1
```

This takes about 30 seconds, or longer for the first build. Tell the user first that Easel's window will open and click through itself, and to leave that window alone. It doesn't touch the clipboard, their files or the installed copy of Easel.

It passes only if the exit code is 0. If it fails, the failed checks are listed. Say whether you think the app or the check is wrong, and why. Never change a check just to make it pass.

## 2. Look at the pictures

The script prints the paths of four sheets. Open the ones your change could affect. If you aren't sure, or there is no change and you were asked for a general check, open all four:

| Sheet | Shows |
|---|---|
| `sheet-1-filters.png` | Every adjustment and filter dialog |
| `sheet-2-dialogs.png` | The other dialogs |
| `sheet-3-menus.png` | The menus, but not their submenus |
| `sheet-4-windows.png` | The main window at each stage, including a small window |

Look for text that is cut off or overlapping, controls that are missing or out of line, and unreadable colours. The sheets shrink the main window, so open the numbered picture in the same folder to see detail.

The `*-window.png` pictures aren't on a sheet. They show the main window behind each open dialog, so open the matching one after changing a filter or its preview.

These look odd but aren't faults:
- `34-refusing-dialog.png` is nearly empty. It's a test of a dialog that refuses to close.
- A hint ending in "..." is shortened on purpose. Text that stops mid-word without it is a fault.
- `07-transform.png` is set up by code, not by dragging, so its numbers may not match the shape. Try a real drag before calling that a bug.

## 3. Check the change itself

Skip this if there is no change.

The self-check covers only what `src/Easel/MainWindow.SelfCheck.cs` tells it to do. If your change isn't covered, add a step there, and a `Capture` if it can be seen. Break the change on purpose to see the new check fail, then restore it.

These aren't covered: the installer, a real pen, dragging files in, the system clipboard, and other display scales.

## 4. Report

Give the pass counts, what you saw in the pictures and anything you couldn't check. Report faults you notice even if your change didn't cause them.
