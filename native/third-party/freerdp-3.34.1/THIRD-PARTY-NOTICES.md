# Native runtime third-party notices

This notice applies to the Windows x64 native runtime package under
`native/runtimes/win-x64/native` and the `licenses` directory copied with the
application. The Windows x64 package contains five DLLs. This notice is not a
complete legal guarantee.

## FreeRDP 3.34.1 and WinPR 3.34.1

- Upstream: `https://github.com/FreeRDP/FreeRDP`, tag `3.34.1`
- Source archive SHA-256: `2f20a4936ee0b996e99f9c4dbedc1aabc5c780552b12a3932871a1e343211c59`
- License: Apache License 2.0
- Packaged license: `licenses/FreeRDP-LICENSE.txt`
- Source license: `native/third-party/freerdp-3.34.1/LICENSE`

WinPR is built from the same FreeRDP source release and is covered by the same
root license.

## OpenSSL 3.5.9

- Upstream: `https://github.com/openssl/openssl`, tag `openssl-3.5.9`
- Source archive SHA-256: `603f5602e2eef00d77fbd429d34dcd5822bb301757a1bc9cdb24c670f1eb859a`
- License: Apache License 2.0
- Packaged license: `licenses/OpenSSL-LICENSE.txt`
- Source license: `native/third-party/openssl-3.5.9/LICENSE.txt`

## CLDR data

Two exact CLDR snapshots are represented in the WinPR timezone tables. Their
license texts are packaged unchanged.

- WindowsZones snapshot `c33a1f0a23e3b676b406345fe0b42c130defc51d`, Unicode
  License V3, packaged as `licenses/CLDR-c33a1f0-LICENSE.txt`
- IANA alias snapshot `7b1090ada749eb29d85d64bfb6c1952671d4b1f5`, combined CLDR
  license text, packaged as `licenses/CLDR-7b1090a-LICENSE.txt`

The 2026 text restricts public distribution of the UTS #35 publication and
grants Unicode License V3 for other repository content. The snapshot used here
is `common/bcp47/timezone.xml`, a CLDR data file, not the UTS #35 publication.

## Remote.FreeRdp.Bridge

The bridge DLL is built from this repository's
`native/Remote.FreeRdp.Bridge` source against the FreeRDP, WinPR and OpenSSL
versions listed above. The package manifest records the SHA-256 of every
packaged DLL.

## MD4 public-domain notice

Files:

- `winpr/libwinpr/crypto/md4.c`
- `winpr/libwinpr/crypto/md4.h`

Original notice from `md4.c`:

```text
/*
 * This is an OpenSSL-compatible implementation of the RSA Data Security, Inc.
 * MD4 Message-Digest Algorithm (RFC 1320).
 *
 * Homepage:
 * http://openwall.info/wiki/people/solar/software/public-domain-source-code/md4
 *
 * Author:
 * Alexander Peslyak, better known as Solar Designer <solar at openwall.com>
 *
 * This software was written by Alexander Peslyak in 2001.  No copyright is
 * claimed, and the software is hereby placed in the public domain.
 * In case this attempt to disclaim copyright and place the software in the
 * public domain is deemed null and void, then the software is
 * Copyright (c) 2001 Alexander Peslyak and it is hereby released to the
 * general public under the following terms:
 *
 * Redistribution and use in source and binary forms, with or without
 * modification, are permitted.
 *
 * There's ABSOLUTELY NO WARRANTY, express or implied.
 *
 * (This is a heavily cut-down "BSD license".)
 *
 * This differs from Colin Plumb's older public domain implementation in that
 * no exactly 32-bit integer data type is required (any 32-bit or wider
 * unsigned integer data type will do), there's no compile-time endianness
 * configuration, and the function prototypes match OpenSSL's.  No code from
 * Colin Plumb's implementation has been reused; this comment merely compares
 * the properties of the two independent implementations.
 *
 * The primary goals of this implementation are portability and ease of use.
 * It is meant to be fast, but not as fast as possible.  Some known
 * optimizations are not included to reduce source code size and avoid
 * compile-time configuration.
 */
```

`md4.h` repeats the copyright and permission grant and ends with
`See md4.c for more information.`

## MD5 public-domain notice

Files:

- `winpr/libwinpr/crypto/md5.c`
- `winpr/libwinpr/crypto/md5.h`

Original notice from `md5.c`:

```text
/*
 * This is an OpenSSL-compatible implementation of the RSA Data Security, Inc.
 * MD5 Message-Digest Algorithm (RFC 1321).
 *
 * Homepage:
 * http://openwall.info/wiki/people/solar/software/public-domain-source-code/md5
 *
 * Author:
 * Alexander Peslyak, better known as Solar Designer <solar at openwall.com>
 *
 * This software was written by Alexander Peslyak in 2001.  No copyright is
 * claimed, and the software is hereby placed in the public domain.
 * In case this attempt to disclaim copyright and place the software in the
 * public domain is deemed null and void, then the software is
 * Copyright (c) 2001 Alexander Peslyak and it is hereby released to the
 * general public under the following terms:
 *
 * Redistribution and use in source and binary forms, with or without
 * modification, are permitted.
 *
 * There's ABSOLUTELY NO WARRANTY, express or implied.
 *
 * (This is a heavily cut-down "BSD license".)
 *
 * This differs from Colin Plumb's older public domain implementation in that
 * no exactly 32-bit integer data type is required (any 32-bit or wider
 * unsigned integer data type will do), there's no compile-time endianness
 * configuration, and the function prototypes match OpenSSL's.  No code from
 * Colin Plumb's implementation has been reused; this comment merely compares
 * the properties of the two independent implementations.
 *
 * The primary goals of this implementation are portability and ease of use.
 * It is meant to be fast, but not as fast as possible.  Some known
 * optimizations are not included to reduce source code size and avoid
 * compile-time configuration.
 */
```

`md5.h` repeats the copyright and permission grant and ends with
`See md5.c for more information.`

## Codec region X11-style notice

File:

- `include/freerdp/codec/region.h`

Original notice:

```text
/**
 * Copyright © 2014 Thincast Technologies GmbH
 * Copyright © 2014 Hardening <contact@hardening-consulting.com>
 *
 * Permission to use, copy, modify, distribute, and sell this software and
 * its documentation for any purpose is hereby granted without fee, provided
 * that the above copyright notice appear in all copies and that both that
 * copyright notice and this permission notice appear in supporting
 * documentation, and that the name of the copyright holders not be used in
 * advertising or publicity pertaining to distribution of the software
 * without specific, written prior permission.  The copyright holders make
 * no representations about the suitability of this software for any
 * purpose.  It is provided "as is" without express or implied warranty.
 *
 * THE COPYRIGHT HOLDERS DISCLAIM ALL WARRANTIES WITH REGARD TO THIS
 * SOFTWARE, INCLUDING ALL IMPLIED WARRANTIES OF MERCHANTABILITY AND
 * FITNESS, IN NO EVENT SHALL THE COPYRIGHT HOLDERS BE LIABLE FOR ANY
 * SPECIAL, INDIRECT OR CONSEQUENTIAL DAMAGES OR ANY DAMAGES WHATSOEVER
 * RESULTING FROM LOSS OF USE, DATA OR PROFITS, WHETHER IN AN ACTION OF
 * CONTRACT, NEGLIGENCE OR OTHER TORTIOUS ACTION, ARISING OUT OF OR IN
 * CONNECTION WITH THE USE OR PERFORMANCE OF THIS SOFTWARE.
 */
```

## UdpAppender X11-style notice

File:

- `winpr/libwinpr/utils/wlog/UdpAppender.h`

Original notice:

```text
/**
 * Copyright © 2015 Thincast Technologies GmbH
 * Copyright © 2015 David FORT <contact@hardening-consulting.com>
 *
 * Permission to use, copy, modify, distribute, and sell this software and
 * its documentation for any purpose is hereby granted without fee, provided
 * that the above copyright notice appear in all copies and that both that
 * copyright notice and this permission notice appear in supporting
 * documentation, and that the name of the copyright holders not be used in
 * advertising or publicity pertaining to distribution of the software
 * without specific, written prior permission.  The copyright holders make
 * no representations about the suitability of this software for any
 * purpose.  It is provided "as is" without express or implied warranty.
 *
 * THE COPYRIGHT HOLDERS DISCLAIM ALL WARRANTIES WITH REGARD TO THIS
 * SOFTWARE, INCLUDING ALL IMPLIED WARRANTIES OF MERCHANTABILITY AND
 * FITNESS, IN NO EVENT SHALL THE COPYRIGHT HOLDERS BE LIABLE FOR ANY
 * SPECIAL, INDIRECT OR CONSEQUENTIAL DAMAGES OR ANY DAMAGES WHATSOEVER
 * RESULTING FROM LOSS OF USE, DATA OR PROFITS, WHETHER IN AN ACTION OF
 * CONTRACT, NEGLIGENCE OR OTHER TORTIOUS ACTION, ARISING OUT OF OR IN
 * CONNECTION WITH THE USE OR PERFORMANCE OF THIS SOFTWARE.
 */
```

## Microsoft Visual C++ runtime

The package does not contain `vcruntime140.dll`, `vcruntime140_1.dll`,
`msvcp140*.dll`, `concrt140.dll`, or other Microsoft runtime files. Deployment
requires the official Microsoft Visual C++ x64 Redistributable runtime; the
verified environment used version `14.52.37029`. Windows UCRT and system DLLs
are provided by Windows and are not redistributed with this package.
