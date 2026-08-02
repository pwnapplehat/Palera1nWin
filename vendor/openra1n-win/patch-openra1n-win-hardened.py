#!/usr/bin/env python3
"""Apply Palera1nWin Windows hardening patches to vendored mineek/openra1n.

Idempotent: safe to re-run. Patches:
  - drop unused openssl include (use inttypes.h for PRIX32)
  - case-insensitive YOLO detection (YOLO:CHECKRA1N etc.)
  - tolerate set_configuration failures (WinUSB/libusbK DFU already configured)
  - claim interface 0 ONLY for Pongo upload reopen (never during checkm8)
  - post-trigger settle so clean-DFU hammering cannot kill YOLO handoff
  - periodic libusb error logging (no more silent forever-wait)
  - unbuffered stdout/stderr for GUI redirection
  - reliable main: check YOLO, boot Pongo, INFO-level milestones
"""
from __future__ import annotations

from pathlib import Path
import re
import sys

HELPER = r'''
static bool
serial_has_yolo(const char *serial) {
	size_t i, n;
	if (serial == NULL) {
		return false;
	}
	n = strlen(serial);
	for (i = 0; i + 5 <= n; i++) {
		if ((serial[i] == 'Y' || serial[i] == 'y')
			&& (serial[i + 1] == 'O' || serial[i + 1] == 'o')
			&& (serial[i + 2] == 'L' || serial[i + 2] == 'l')
			&& (serial[i + 3] == 'O' || serial[i + 3] == 'o')
			&& serial[i + 4] == ':') {
			return true;
		}
	}
	return false;
}
'''

WAIT_USB = r'''static bool
wait_usb_handle(usb_handle_t *handle, usb_check_cb_t usb_check_cb, void *arg) {
	unsigned attempts = 0;
	int init_ret;

	init_ret = libusb_init(NULL);
	if (init_ret != LIBUSB_SUCCESS) {
		LOG_ERROR("libusb_init failed: %s", libusb_strerror(init_ret));
		return false;
	}

	for (;;) {
		int open_ret = 0;
		libusb_device_handle *dev = NULL;
		libusb_device **list = NULL;
		ssize_t cnt;
		ssize_t i;

		/* Prefer explicit enumeration so we can log open failures per device. */
		cnt = libusb_get_device_list(NULL, &list);
		if (cnt < 0) {
			if ((attempts++ % 400) == 0) {
				LOG_ERROR("libusb_get_device_list: %s", libusb_strerror((int)cnt));
			}
			sleep_ms(usb_timeout ? usb_timeout : 5);
			continue;
		}

		for (i = 0; i < cnt; i++) {
			struct libusb_device_descriptor desc;
			if (libusb_get_device_descriptor(list[i], &desc) != LIBUSB_SUCCESS) {
				continue;
			}
			if (desc.idVendor != handle->vid || desc.idProduct != handle->pid) {
				continue;
			}
			open_ret = libusb_open(list[i], &dev);
			if (open_ret != LIBUSB_SUCCESS) {
				if ((attempts % 400) == 0) {
					LOG_ERROR("libusb_open(05ac:%04x) failed: %s",
						handle->pid, libusb_strerror(open_ret));
				}
				dev = NULL;
				continue;
			}
			break;
		}
		libusb_free_device_list(list, 1);

		if (dev == NULL) {
			if ((attempts++ % 400) == 0) {
				LOG_INFO("Still waiting for DFU 05ac:%04x (open failed or absent)", handle->pid);
			}
			sleep_ms(usb_timeout ? usb_timeout : 5);
			continue;
		}

		handle->device = dev;

		{
			int cfg = -1;
			int cfg_ret = libusb_get_configuration(handle->device, &cfg);
			int set_ret = LIBUSB_SUCCESS;

			if (cfg_ret != LIBUSB_SUCCESS || cfg != 1) {
				set_ret = libusb_set_configuration(handle->device, 1);
				/* DFU is often already configured; BUSY/NOT_FOUND/INVALID are OK. */
				if (set_ret != LIBUSB_SUCCESS
					&& set_ret != LIBUSB_ERROR_BUSY
					&& set_ret != LIBUSB_ERROR_NOT_FOUND
					&& set_ret != LIBUSB_ERROR_INVALID_PARAM) {
					if ((attempts % 400) == 0) {
						LOG_ERROR("libusb_set_configuration(1) failed: %s (cfg_get=%s cfg=%d)",
							libusb_strerror(set_ret),
							cfg_ret == LIBUSB_SUCCESS ? "ok" : libusb_strerror(cfg_ret),
							cfg);
					}
					libusb_close(handle->device);
					handle->device = NULL;
					attempts++;
					sleep_ms(usb_timeout ? usb_timeout : 5);
					continue;
				}
			}

			/* Do NOT claim before the DFU serial/CPID check — claiming first can
			 * break string-descriptor reads on WinUSB/libusbK Apple DFU.
			 *
			 * Critical: stock openra1n never claims during checkm8. Claiming
			 * interface 0 across stages + libusb_reset_device makes Windows
			 * soft-reset DFU back to clean iBoot (yolo=no) instead of YOLO.
			 * Only claim for the Pongo upload reopen (usb_check_cb == NULL). */
			if (usb_check_cb == NULL || usb_check_cb(handle, arg)) {
				if (usb_check_cb == NULL) {
					(void)libusb_claim_interface(handle->device, 0);
				}
				LOG_INFO("Opened DFU 05ac:%04x (set_config=%s claim=%s)",
					handle->pid,
					set_ret == LIBUSB_SUCCESS ? "ok/skip" : libusb_strerror(set_ret),
					usb_check_cb == NULL ? "upload" : "no");
				return true;
			}

			if ((attempts % 50) == 0) {
				LOG_ERROR("DFU device opened but check callback rejected it (bad serial/cpid?)");
			}
			libusb_close(handle->device);
			handle->device = NULL;
		}

		attempts++;
		/* Rejected opens (unreadable serial after re-enum) must not spin at usb_timeout=5.
		 * Hammering blocks Windows PnP from completing YOLO → WinUSB. */
		sleep_ms(usb_timeout >= 100 ? usb_timeout : 250);
	}
}
'''

NEW_MAIN = r'''int main(int argc, char **argv) {
	int upload_only = 0;
	int ai;

	/* Line-buffer so redirected GUI runners see progress before exit. */
	setvbuf(stdout, NULL, _IONBF, 0);
	setvbuf(stderr, NULL, _IONBF, 0);

	for (ai = 1; ai < argc; ai++) {
		if (strcmp(argv[ai], "--upload-only") == 0 || strcmp(argv[ai], "-u") == 0) {
			upload_only = 1;
		}
	}

	LOG_RAINBOW("-=-=- openra1n (Palera1nWin) -=-=-");
	{
		usb_handle_t handle;
		usb_timeout = 5;
		usb_abort_timeout_min = 0;

		if (upload_only) {
			LOG_INFO("Upload-only mode: waiting for YOLO DFU then booting PongoOS");
		} else {
			LOG_INFO("Waiting for DFU (YOLO: any case skips exploit)");
		}

		if (!gaster_checkm8(&handle)) {
			LOG_ERROR("checkm8/YOLO failed / device left DFU");
			return EXIT_FAILURE;
		}

		LOG_INFO("YOLO ready - booting PongoOS");
		sleep_ms(1000);
		checkm8_boot_pongo(&handle);
		LOG_INFO("Pongo upload finished - look for 05ac:4141");
		return EXIT_SUCCESS;
	}
}
'''


def replace_once(text: str, old: str, new: str, label: str) -> str:
    if new.strip() in text and old not in text:
        print(f"skip {label} (already applied)")
        return text
    if old not in text:
        raise SystemExit(f"missing anchor for {label}")
    return text.replace(old, new, 1)


def main() -> None:
    path = Path(sys.argv[1] if len(sys.argv) > 1 else "openra1n.c")
    t = path.read_text(encoding="utf-8", errors="replace")

    t = t.replace("#\tinclude <openssl/evp.h>\n", "#\tinclude <inttypes.h>\n")
    t = t.replace("#include <openssl/evp.h>\n", "#include <inttypes.h>\n")
    if "#include <inttypes.h>" not in t and "#\tinclude <inttypes.h>" not in t:
        raise SystemExit("inttypes include missing after openssl swap")

    if "serial_has_yolo" not in t:
        anchor = 'static const char *pwnd_str = " YOLO:checkra1n";'
        if anchor not in t:
            raise SystemExit("pwnd_str missing")
        t = t.replace(anchor, anchor + "\n" + HELPER, 1)

    old_pwned = "\t\t\t*(bool *)pwned = strstr(usb_serial_num, pwnd_str) != NULL;"
    new_pwned = "\t\t\t*(bool *)pwned = serial_has_yolo(usb_serial_num);"
    if old_pwned in t:
        t = t.replace(old_pwned, new_pwned, 1)
    elif "serial_has_yolo(usb_serial_num)" not in t:
        raise SystemExit("pwned assign missing")

    # Log serial + CPID:8015 fallback when SRTG string is missing (common on some YOLO enums).
    old_cpid_tail = """\t\tif(cpid != 0) {
\t\t\t*(bool *)pwned = serial_has_yolo(usb_serial_num);
\t\t\tret = true;
\t\t}
\t\tfree(usb_serial_num);
\t}
\treturn ret;
}"""
    new_cpid_tail = """\t\tif(cpid == 0 && strstr(usb_serial_num, "CPID:8015") != NULL) {
\t\t\t/* SRTG missing but Windows/USB serial still carries CPID (iPhone 8/X T8015). */
\t\t\tcpid = 0x8015;
\t\t\tconfig_hole = 6;
\t\t\tconfig_overwrite_pad = 0x540;
\t\t\ttlbi = 0x1000004AC;
\t\t\tnop_gadget = 0x10000A9C4;
\t\t\tret_gadget = 0x100000148;
\t\t\tpatch_addr = 0x10000624C;
\t\t\tttbr0_addr = 0x18000C000;
\t\t\tfunc_gadget = 0x10000A9AC;
\t\t\twrite_ttbr0 = 0x10000045C;
\t\t\tmemcpy_addr = 0x10000E9D0;
\t\t\taes_crypto_cmd = 0x100009E9C;
\t\t\tboot_tramp_end = 0x18001C000;
\t\t\tttbr0_vrom_off = 0x400;
\t\t\tttbr0_sram_off = 0x600;
\t\t\tgUSBSerialNumber = 0x180003A78;
\t\t\tdfu_handle_request = 0x180008638;
\t\t\tusb_core_do_transfer = 0x10000B9A8;
\t\t\tdfu_handle_bus_reset = 0x180008668;
\t\t\tinsecure_memory_base = 0x18001C000;
\t\t\thandle_interface_request = 0x10000BCCC;
\t\t\tusb_create_string_descriptor = 0x10000AE80;
\t\t\tusb_serial_number_string_descriptor = 0x1800008FA;
\t\t\tLOG_INFO("Mapped CPID:8015 from serial (SRTG absent)");
\t\t}
\t\tif(cpid != 0) {
\t\t\t*(bool *)pwned = serial_has_yolo(usb_serial_num);
\t\t\tLOG_INFO("DFU serial OK cpid=0x%x yolo=%s", cpid, *(bool *)pwned ? "yes" : "no");
\t\t\tLOG_INFO("serial=%s", usb_serial_num);
\t\t\tret = true;
\t\t} else {
\t\t\tLOG_ERROR("Unrecognized DFU serial (no SRTG/CPID map): %s", usb_serial_num);
\t\t}
\t\tfree(usb_serial_num);
\t} else {
\t\tLOG_ERROR("Failed to read DFU USB serial string descriptor");
\t}
\treturn ret;
}"""
    if "Mapped CPID:8015 from serial" not in t:
        if old_cpid_tail not in t:
            raise SystemExit("cpid tail missing for fallback patch")
        t = t.replace(old_cpid_tail, new_cpid_tail, 1)
    else:
        print("skip cpid fallback (already applied)")

    # Replace wait_usb_handle (HAVE_LIBUSB implementation only).
    m = re.search(
        r"static bool\nwait_usb_handle\(usb_handle_t \*handle, usb_check_cb_t usb_check_cb, void \*arg\) \{\n"
        r"\tif\(libusb_init\(NULL\) == LIBUSB_SUCCESS\) \{\n"
        r".*?\n\treturn false;\n\}\n",
        t,
        re.S,
    )
    if m is None:
        # Already hardened once — refresh if still claiming during checkm8.
        m2 = re.search(
            r"static bool\nwait_usb_handle\(usb_handle_t \*handle, usb_check_cb_t usb_check_cb, void \*arg\) \{.*?\n\}\n",
            t,
            re.S,
        )
        if m2 and "Still waiting for DFU 05ac:" in m2.group(0):
            if "sleep_ms(usb_timeout >= 100 ? usb_timeout : 250)" in m2.group(0):
                print("skip wait_usb_handle (already checkm8-safe + backoff)")
            else:
                t = t[: m2.start()] + WAIT_USB + t[m2.end() :]
                print("refreshed wait_usb_handle (post-trigger backoff)")
        else:
            raise SystemExit("wait_usb_handle (libusb) missing")
    else:
        t = t[: m.start()] + WAIT_USB + t[m.end() :]

    # Serial descriptor reads need >> checkm8 race timeout (5ms).
    if "if(usb_timeout < 500)" not in t:
        old_serial = """static char *
get_usb_serial_number(usb_handle_t *handle) {
	transfer_ret_t transfer_ret;
	uint8_t buf[UINT8_MAX];
	char *str = NULL;
	size_t i, sz;

	if(send_usb_control_request(handle, 0x80, 6, 1U << 8U, 0, &device_descriptor, sizeof(device_descriptor), &transfer_ret) && transfer_ret.ret == USB_TRANSFER_OK && transfer_ret.sz == sizeof(device_descriptor) && send_usb_control_request(handle, 0x80, 6, (3U << 8U) | device_descriptor.i_serial_number, 0x409, buf, sizeof(buf), &transfer_ret) && transfer_ret.ret == USB_TRANSFER_OK && transfer_ret.sz == buf[0] && (sz = buf[0] / 2) != 0 && (str = malloc(sz)) != NULL) {
		for(i = 0; i < sz; ++i) {
			str[i] = (char)buf[2 * (i + 1)];
		}
		str[sz - 1] = '\\0';
	}
	return str;
}"""
        new_serial = """static char *
get_usb_serial_number(usb_handle_t *handle) {
	transfer_ret_t transfer_ret;
	uint8_t buf[UINT8_MAX];
	char *str = NULL;
	size_t i, sz;
	/* checkm8 stages use usb_timeout=5 for the race. String-descriptor reads after
	 * re-enumeration need a real window — 5ms fails and the wait loop then hammers
	 * open+fail at ~30Hz, which blocks Windows from finishing YOLO/WinUSB enum. */
	unsigned saved_timeout = usb_timeout;
	if(usb_timeout < 500) {
		usb_timeout = 500;
	}

	if(send_usb_control_request(handle, 0x80, 6, 1U << 8U, 0, &device_descriptor, sizeof(device_descriptor), &transfer_ret) && transfer_ret.ret == USB_TRANSFER_OK && transfer_ret.sz == sizeof(device_descriptor) && send_usb_control_request(handle, 0x80, 6, (3U << 8U) | device_descriptor.i_serial_number, 0x409, buf, sizeof(buf), &transfer_ret) && transfer_ret.ret == USB_TRANSFER_OK && transfer_ret.sz == buf[0] && (sz = buf[0] / 2) != 0 && (str = malloc(sz)) != NULL) {
		for(i = 0; i < sz; ++i) {
			str[i] = (char)buf[2 * (i + 1)];
		}
		str[sz - 1] = '\\0';
	}
	usb_timeout = saved_timeout;
	return str;
}"""
        if old_serial not in t:
            raise SystemExit("get_usb_serial_number missing for timeout patch")
        t = t.replace(old_serial, new_serial, 1)

    # Rate-limit serial-fail log spam.
    if "serial_fail_logs" not in t:
        t = t.replace(
            '\t\tLOG_ERROR("Failed to read DFU USB serial string descriptor");',
            '''\t\tstatic unsigned serial_fail_logs;
\t\tif((serial_fail_logs++ % 20) == 0) {
\t\t\tLOG_ERROR("Failed to read DFU USB serial string descriptor (settling?)");
\t\t}''',
            1,
        )

    # close_usb_handle: release interface before close (upload path claims).
    old_close = """static void
close_usb_handle(usb_handle_t *handle) {
	libusb_close(handle->device);
	libusb_exit(NULL);
}"""
    new_close = """static void
close_usb_handle(usb_handle_t *handle) {
	if(handle->device != NULL) {
		/* Harmless if we never claimed (checkm8 path). Required if Pongo upload claimed. */
		(void)libusb_release_interface(handle->device, 0);
		libusb_close(handle->device);
		handle->device = NULL;
	}
	libusb_exit(NULL);
}"""
    if "libusb_release_interface(handle->device, 0)" not in t:
        if old_close not in t:
            raise SystemExit("close_usb_handle missing for release patch")
        t = t.replace(old_close, new_close, 1)

    # gaster_checkm8: post-trigger park (no DFU reopen — host PnP owns YOLO).
    if "TRIGGER_HANDOFF" not in t:
        m = re.search(
            r"static bool\ngaster_checkm8\(usb_handle_t \*handle\) \{.*?\n\treturn stage == STAGE_PWNED;\n\}\n",
            t,
            re.S,
        )
        if not m:
            raise SystemExit("gaster_checkm8 missing")
        new_gaster = r'''static bool
gaster_checkm8(usb_handle_t *handle) {
	enum {
		STAGE_RESET,
		STAGE_SETUP,
		STAGE_SPRAY,
		STAGE_PATCH,
		STAGE_PWNED
	} stage = STAGE_RESET;
	bool ret, pwned;
	bool just_triggered = false;

	init_usb_handle(handle, APPLE_VID, DFU_MODE_PID);
	while(stage != STAGE_PWNED && wait_usb_handle(handle, checkm8_check_usb_device, &pwned)) {
		if(!pwned) {
			/*
			 * After a successful trigger USB sequence, the next DFU open must be
			 * YOLO. If we instead see clean DFU (SRTG intact), the race missed.
			 * Immediately restarting Stage 1 within ~300ms — what Windows often
			 * re-enums as — both destroys a forming YOLO handoff and collapses
			 * the next spray/patch timing window. Settle before retrying.
			 */
			if(just_triggered) {
				LOG_INFO("Post-trigger re-enum is clean DFU (checkm8 race missed) — settling before retry");
				close_usb_handle(handle);
				sleep_ms(2000);
				just_triggered = false;
				stage = STAGE_RESET;
				continue;
			}
			if(stage == STAGE_RESET) {
				ret = checkm8_stage_reset(handle);
				stage = STAGE_SETUP;
			} else if(stage == STAGE_SETUP) {
    			LOG_INFO("Setting up the exploit (this is the heap spray)");
				ret = checkm8_stage_setup(handle);
				stage = STAGE_SPRAY;
			} else if(stage == STAGE_SPRAY) {
				ret = checkm8_stage_spray(handle);
				stage = STAGE_PATCH;
			} else {
				LOG_INFO("Right before trigger (this is the real bug setup)");
				ret = checkm8_stage_patch(handle);
				stage = STAGE_RESET;
				just_triggered = ret;
			}
			if(ret) {
				LOG_DEBUG("Stage %d succeeded", stage);
			} else {
				LOG_ERROR("Stage %d failed", stage);
				stage = STAGE_RESET;
				just_triggered = false;
			}
			reset_usb_handle(handle);
			close_usb_handle(handle);
			if(just_triggered) {
				unsigned park;
				/*
				 * Proven success path (session-180152): after trigger, openra1n must
				 * NOT reopen DFU. Device re-enums YOLO on WinUSB; libusb_open IO-errors;
				 * GUI detects YoloDfu and kills us for upload-only.
				 *
				 * Reopening (even once) after ~8–15s with unreadable serial both
				 * blocks PnP and caused the GUI to abort before YOLO/retry.
				 * Park and only probe if the host never handed off.
				 */
				LOG_INFO("Trigger sent — parking for host YOLO detection (not reopening DFU)");
				LOG_INFO("TRIGGER_HANDOFF: waiting for GUI YoloDfu/WinUSB stop");
				for(park = 0; park < 60; park++) {
					sleep_ms(1000);
					if((park % 10) == 9) {
						LOG_INFO("Still parked for YOLO handoff (%us)", park + 1);
					}
				}
				LOG_INFO("Park ended — probing DFU (clean=retry exploit, YOLO=done)");
				/* Keep just_triggered so a clean-DFU open settles before Stage 1. */
			}
		} else {
			stage = STAGE_PWNED;
			just_triggered = false;
			close_usb_handle(handle);
		}
	}
	return stage == STAGE_PWNED;
}
'''
        t = t[: m.start()] + new_gaster + t[m.end() :]
        print("applied/refreshed gaster_checkm8 (TRIGGER_HANDOFF park)")
    else:
        print("skip gaster_checkm8 (already TRIGGER_HANDOFF park)")

    # Promote key Pongo milestones to INFO so GUI captures them.
    t = t.replace('LOG_DEBUG("pongoOS sent, should be booting");',
                  'LOG_INFO("pongoOS sent, should be booting");')
    t = t.replace('LOG_DEBUG("Waiting for device to be ready");',
                  'LOG_INFO("Waiting for device to be ready for Pongo upload");')

    m = re.search(r"int main\(int argc, char \*\*argv\) \{.*?\n\}", t, re.S)
    if not m:
        raise SystemExit("main missing")
    if "Palera1nWin" in m.group(0) and "upload-only" in m.group(0):
        print("skip main (already hardened)")
    else:
        t = t[: m.start()] + NEW_MAIN + t[m.end() :]

    path.write_text(t, encoding="utf-8", newline="\n")
    print(f"patched {path}")
    print(f"  serial_has_yolo={'yes' if 'serial_has_yolo' in t else 'no'}")
    print(f"  wait_diag={'yes' if 'Still waiting for DFU' in t else 'no'}")
    print(f"  main_pw={'yes' if 'Palera1nWin' in t else 'no'}")


if __name__ == "__main__":
    main()
