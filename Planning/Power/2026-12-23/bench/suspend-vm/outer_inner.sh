export PATH=$PATH:/usr/sbin HOME=$B/home DOTNET_CLI_TELEMETRY_OPTOUT=1
mount -t tmpfs t /run; mount -t sysfs s /sys; ip link set lo up
ip tuntap add s0 mode tap; ip addr add 11.7.0.2/24 dev s0; ip link set s0 up; ip route add default via 11.7.0.9
for a in 12.9.9.7 12.9.9.8 12.9.9.9 12.9.9.53; do ip addr add $a/32 dev lo; done; tc qdisc add dev s0 root netem delay 40ms limit 5000
python3 $B/gen.py 12.9.9.9 & python3 $B/stun.py 12.9.9.7 12.9.9.8 > /dev/null & python3 $B/dns.py serve 12.9.9.53 4443 moz.test=11.7.0.2 stun.test=12.9.9.7 stun2.test=12.9.9.8 &
(cd $B/$SRV; ASPNETCORE_URLS=http://0.0.0.0:6889 UseInternalSocks5Proxy=true Socks5Port=20793 MOZ_PUBLIC_IP=11.7.0.2 MOZ_ROAM_ENABLED=true MOZ_ROAM_SEED=benchseed MOZ_MPROAM_TCP_PORTS="993 4381" exec dotnet DirtySocksASP.dll > $V/log/$NAME.server 2>&1) &
exec 3>/dev/null; qemu-system-x86_64 -enable-kvm -cpu host -m 1100 -smp 2 -nodefaults -display none -no-reboot -global PIIX4_PM.disable_s3=0 -kernel /boot/vmlinuz-$(uname -r) -initrd $V/ird.gz \
 -append "console=ttyS0 quiet net.ifnames=0 NAME=$NAME CLI=$CLI T=$T LINE=$LINE SLEEPS=$SLEEPS WIFI=${WIFI:-4}" -drive file=$V/root.img,if=virtio,format=raw,snapshot=on -netdev tap,id=n,ifname=s0,script=no,downscript=no -device virtio-net-pci,netdev=n -serial file:$V/log/$NAME.serial -device virtio-rng-pci
