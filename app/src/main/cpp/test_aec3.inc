#include <cstdio>
#include <random>
#include <vector>
int main() {
    Engine engine;
    std::mt19937 rng(44);
    std::uniform_int_distribution<int> noise(-10000,10000);
    int16_t stereo[2*N], mic[N], history[48000]{};
    std::vector<double> local, rendered;
    double pre=0, post=0, near=0, mixed=0;
    int pos=0, a=0,b=0,c=0;
    for(int f=0;f<1200;++f){
        for(int i=0;i<N;++i){
            a=(a*3+noise(rng))/4;
            b=(b*3+noise(rng))/4;
            c=f<940?0:(c*3+noise(rng))/4;
            stereo[2*i]=a; stereo[2*i+1]=b;
            history[pos]=a/3+b/5;
            int echo=history[(pos+48000-1701)%48000]+history[(pos+48000-2193)%48000]/3;
            mic[i]=echo+c;
            pos=(pos+1)%48000;
            if(f>=680 && f<930)pre+=double(echo)*echo;
            if(f>=1030) {near+=double(c)*c; local.push_back(c);}
        }
        engine.run(mic,stereo,false);
        for(auto sample:mic){
            if(f>=680 && f<930) post+=double(sample)*sample;
            if(f>=1030) {mixed+=double(sample)*sample; rendered.push_back(sample);}
        }
    }
    printf("AEC3 48k stereo reference: %.2f dB echo reduction, %.2f dB mixed vs local energy\n",10*log10(pre/(post+1)),10*log10(mixed/near));
    // Aligned correlation also penalizes a residual echo masquerading as
    // preserved near-end energy. Estimate the algorithmic delay on a prefix.
    double best = 0;
    int delay = 0;
    for (int lag = 0; lag < 1440; ++lag) {
        double dot = 0;
        for (int i=0; i<12000; ++i) dot += local[i]*rendered[i+lag];
        if (dot>best) { best=dot; delay=lag; }
    }
    double xx=0, xy=0, yy=0;
    for (size_t i=12000; i+delay<local.size(); ++i) {
        xx+=local[i]*local[i];
        xy+=local[i]*rendered[i+delay];
        yy+=rendered[i+delay]*rendered[i+delay];
    }
    const double similarity=xy/std::sqrt(xx*yy);
    printf("Near-end aligned correlation %.3f, best lag %d samples\n",similarity,delay);
    return !(post<pre*.1 && mixed>near*.25 && mixed<near*1.6 && similarity>.50);
}
