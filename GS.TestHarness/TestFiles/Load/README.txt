The Load test's built-in files (scenarios such as S5.json, and limits.json) live in this folder.

To change one, or add your own, put a copy in Documents\GS.TestHarness\Load (beside the Reports folder), not here:
the install folder may not be writable, and an upgrade replaces what is here. A file there with the same name
replaces the built-in one, and the report says which file a run used.
