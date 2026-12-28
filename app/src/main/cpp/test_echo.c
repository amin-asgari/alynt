// Offline numerical test vectors only. Does not read or play any audio.
#include "echo.c"
#include <math.h>
#include <stdio.h>
static uint32_t seed=7;
static int random_value(void) {
    seed=1664525u*seed+1013904223u;
    return (int)(seed>>16)-32768;
}
int main(void) {
    int16_t mic[FRAME],ref[FRAME],out[FRAME],history[RATE]={0};
    double pre=0,post=0,near=0,mixed=0;
    int pos=0,far=0,local=0;
    Echo *e=open_echo();
    for(int f=0;f<800;f++){
        for(int i=0;i<FRAME;i++){
            far=(far*3+random_value()/2)/4;
            ref[i]=history[pos]=far;
            int echo=history[(pos+RATE-2217)%RATE]/2+history[(pos+RATE-2870)%RATE]/6;
            local=f<600?0:(local*2+random_value()/2)/3;
            mic[i]=(int16_t)(echo+local);
            pos=(pos+1)%RATE;
            if(f>=400 && f<600)pre+=(double)echo*echo;
            if(f>=650) near+=(double)local*local;
        }
        filter(e,mic,ref,out);
        for(int i=0;i<FRAME;i++) {
            if(f>=400 && f<600)post+=(double)out[i]*out[i];
            if(f>=650)mixed+=(double)out[i]*out[i];
        }
    }
    close_echo(e);
    printf("Synthetic echo reduction %.2f dB; double-talk output to local energy %.2f dB\n",10*log10(pre/post),10*log10(mixed/near));
    return !(post < pre*0.1 && mixed>near*0.30 && mixed<near*1.50);
}
