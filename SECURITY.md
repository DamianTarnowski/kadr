# Security

Kadr reads files from strangers, so a file that breaks it is a security bug. Please report privately, not in a public issue: open the **Security** tab of this repository and choose **Report a vulnerability**. If you can, attach the file.

These count:

- an exception from `Photo.Process` or `PhotoHeader` caused by the content of a file,
- a hang, or time and memory out of proportion to `PhotoLimits`,
- anything from the original other than its pixels in the result: location, a thumbnail, comments, a profile,
- pixels in the result that did not come from the file.

Fixes go into the newest version only.
