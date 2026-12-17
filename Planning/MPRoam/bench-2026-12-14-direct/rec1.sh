cd "$(dirname "$0")"; export TMO=80 NAT=${NAT:-cone}
t(){ echo; timeout 100 bash runR.sh 2>&1 | grep -av "^Shell\|Interfaces for"; }
I='$N iptables -I FORWARD'; Dd='$N iptables -D FORWARD'
di='-i n0 -p udp --dport 61000:65535 -j DROP'; do_='-i n1 -p udp --sport 61000:65535 -j DROP'
ro='-i n0 -p udp --dport 10000:60999 -j DROP'; rO='-i n1 -p udp --sport 10000:60999 -j DROP'
for c in $*; do
 case $c in
 direct) R="$di|$do_";; roam) R="$ro|$rO";; udp) R="-p udp -j DROP";; tcp) R="-p tcp -j DROP";; tcprst) R="-p tcp -j REJECT --reject-with tcp-reset";; all*) R="-j DROP";; esac
 a=; b=; IFS='|'; for r in $R; do a="$a$I $r;"; b="$b$Dd $r;"; done; unset IFS
 U=15; [ $c = all5 ] && U=5; [ $c = all20 ] && U=20
 NAME=R$SFX-$c DROP="$a" BACK="$b" U=$U t
done
