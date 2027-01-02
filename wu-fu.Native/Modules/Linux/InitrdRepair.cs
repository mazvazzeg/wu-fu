namespace WuFu.Native;

// Fixed operation for both transports. Kernel versions and link targets come
// exclusively from the host, never from a saved scan or a controller argument.
internal static class InitrdRepair
{
    internal static string? Explain(string line) => line switch
    {
        "wu-fu-initrd: busy" => "Another initrd repair is active or /boot cannot be locked.",
        "wu-fu-initrd: boot" => "Check the /boot mount, GRUB configuration and update-grub.",
        "wu-fu-initrd: audit" => "Cannot confirm a clean dpkg state.",
        "wu-fu-initrd: kernel" => "Check the installed kernel, modules, initrd path and initramfs-tools.",
        "wu-fu-initrd: link" => "Cannot safely match a broken initrd link to its installed vmlinuz kernel.",
        "wu-fu-initrd: image" => "Failed to generate a nonempty initrd image.",
        "wu-fu-initrd: pending" => "Cannot update the GRUB recovery marker in /boot.",
        "wu-fu-initrd: grub" => "GRUB refresh failed. Check /boot/grub/grub.cfg before restarting.",
        "wu-fu-initrd: refresh" => "Updating GRUB configuration.",
        "wu-fu-initrd: linked" => "Restored a broken initrd link.",
        _ => null
    };

    internal static readonly string Script = ("""
        export LC_ALL=C PATH=/usr/sbin:/usr/bin:/sbin:/bin
        set -f
        exec </dev/null
        fail() { echo "wu-fu-initrd: $1" >&2; exit 1; }
        exec 9</boot || fail boot
        flock -n 9 || fail busy
        if [ -f /etc/fstab ]; then
          separate=$(awk '!/^[[:space:]]*#/ && $2 == "/boot" { print "yes"; exit }' /etc/fstab) || fail boot
          [ -z "$separate" ] || mountpoint -q /boot || fail boot
        fi
        [ -x /usr/sbin/update-grub ] && [ -f /boot/grub/grub.cfg ] || fail boot
        marker=/boot/.wu-fu-grub-pending
        [ ! -L "$marker" ] || fail pending
        checks=$(
        """ + "\n" + AptHealth.Probe + "\n" + """
        ) || fail audit
        valid_kernel() {
          case "$1" in ''|[!0-9]*|*[!0-9a-zA-Z.+_~-]*) return 1;; esac
          [ -f "/boot/vmlinuz-$1" ] && [ ! -L "/boot/vmlinuz-$1" ] || return 1
          for pkg in "linux-image-$1" "linux-image-unsigned-$1"; do
            if [ "$(/usr/bin/dpkg-query -W -f='${db:Status-Status}' "$pkg" 2>/dev/null)" = installed ]; then return 0; fi
          done
          return 1
        }
        missing=
        links=
        refresh=no
        while read -r tag arg; do
          case "$tag" in
            '#missing')
              valid_kernel "$arg" && [ -d "/lib/modules/$arg" ] && [ -x /usr/sbin/update-initramfs ] || fail kernel
              image="/boot/initrd.img-$arg"
              [ ! -L "$image" ] && { [ ! -e "$image" ] || [ -f "$image" ]; } || fail kernel
              missing="$missing $arg";;
            '#broken') links="$links $arg";;
            '#grub') refresh=yes;;
            '#end') ;;
            *) fail audit;;
          esac
        done <<EOF
        $checks
        EOF
        [ -n "$missing$links" ] || [ "$refresh" = yes ] || exit 0

        # Leave a restart blocker across interruption or a failed update-grub.
        # A retry can refresh GRUB without touching already recovered images.
        mark_pending() { [ -d "$marker" ] || mkdir -m 700 "$marker" || fail pending; }
        for ver in $missing; do
          image="/boot/initrd.img-$ver"
          [ ! -L "$image" ] || fail kernel
          mode=-c
          if [ -e "$image" ]; then
            [ -f "$image" ] || fail kernel
            [ ! -s "$image" ] || continue
            mode=-u
          fi
          mark_pending
          /usr/sbin/update-initramfs "$mode" -k "$ver" || fail image
          [ -f "$image" ] && [ -s "$image" ] && [ ! -L "$image" ] || fail image
        done
        for link in $links; do
          if [ -f "$link" ] && [ -s "$link" ]; then continue; fi
          case "$link" in
            /initrd.img) sibling=/vmlinuz;;
            /boot/initrd.img) sibling=/boot/vmlinuz;;
            *) fail link;;
          esac
          kernel=$(readlink -e -- "$sibling") || fail link
          ver=${kernel#/boot/vmlinuz-}
          valid_kernel "$ver" || fail link
          image="/boot/initrd.img-$ver"
          [ -f "$image" ] && [ -s "$image" ] && [ ! -L "$image" ] || fail link
          [ -L "$link" ] || fail link
          mark_pending
          ln -sfnT -- "$image" "$link" || fail link
          [ -f "$link" ] && [ -s "$link" ] || fail link
          echo 'wu-fu-initrd: linked'
        done
        [ -d "$marker" ] || exit 0
        echo 'wu-fu-initrd: refresh'
        /usr/sbin/update-grub && [ -s /boot/grub/grub.cfg ] || fail grub
        rmdir "$marker" || fail pending
        """).Replace("\r", "");
}
