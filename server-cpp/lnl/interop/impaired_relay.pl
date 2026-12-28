use strict;
use warnings;
use IO::Select;
use IO::Socket::INET;
use Socket qw(inet_aton sockaddr_in);
use Time::HiRes qw(time);
my ($port,$seed,$mode)=@ARGV;
my ($drop_every,$dup_every,$delay_every) = $mode eq "wrap" ? (997,211,97) : (37,29,13);
my $front=IO::Socket::INET->new(LocalAddr=>'127.0.0.1',LocalPort=>$port+2,Proto=>'udp') or die $!;
my $upstream=sockaddr_in($port,inet_aton('127.0.0.1'));
my $back=IO::Socket::INET->new(LocalAddr=>'127.0.0.1',LocalPort=>0,Proto=>'udp') or die $!;
my $readable=IO::Select->new($front,$back);
my ($client,@queue);
my ($count,$drop,$dup,$delayed,$reordered)=(0,0,0,0,0);
my @highest=(0,0);
$SIG{TERM}=sub { print "relay packets=$count dropped=$drop duplicated=$dup delayed=$delayed reordered=$reordered\n"; exit($drop && $dup && $reordered ? 0 : 3); };
while(1) {
    for my $sock ($readable->can_read(0.002)) {
        my $address=recv($sock,my $data,65535,0);
        defined $address or die $!;
        next if $sock==$back && $address ne $upstream;
        $client=$address if $sock==$front;
        next unless defined $client;
        ++$count;
        my $sample=$count+$seed;
        if($sample%$drop_every==0){++$drop;next;}
        my $lag=$sample%$delay_every==0 ? 0.020 : 0;
        ++$delayed if $lag;
        my $item=[time()+$lag,$sock==$front ? 1 : 0,$data,$client,$count,0];
        push @queue,$item;
        if($sample%$dup_every==0){push @queue,[$item->[0]+0.004,@$item[1..4],1];++$dup;}
    }
    my $now=time();
    my @pending;
    for my $p (@queue) {
        if($p->[0]>$now){push @pending,$p;next;}
        if(!$p->[5]) {
            if($p->[4]<$highest[$p->[1]]) {++$reordered;}
            else {$highest[$p->[1]]=$p->[4];}
        }
        if($p->[1]){defined $back->send($p->[2],0,$upstream) or die $!;}
        else{defined $front->send($p->[2],0,$p->[3]) or die $!;}
    }
    @queue=@pending;
}
