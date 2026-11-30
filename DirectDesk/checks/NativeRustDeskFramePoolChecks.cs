using System;

namespace DirectDesk
{
    internal static partial class Checks
    {
        private static void NativeRustDeskFramePoolCheck()
        {
            const int width=1920,height=1080,stride=width*4;
            var pool=new NativeRustDeskFramePool();
            using(var first=pool.Rent(width,height,stride))
            {
                first.Pixels[0]=42;
                byte[] firstBuffer=first.Pixels;
                using(var second=pool.Rent(width,height,stride))
                {
                    Require(!ReferenceEquals(firstBuffer,second.Pixels),"a frame still in use was returned to the reader");
                    second.Pixels[0]=17;
                    first.Dispose();
                    first.Dispose();
                    using(var latest=pool.Rent(width,height,stride))
                    {
                        Require(ReferenceEquals(firstBuffer,latest.Pixels),"a dropped 1080p frame buffer was not reused");
                        latest.Pixels[0]=9;
                        Require(second.Pixels[0]==17,"overwriting one frame changed a frame still being displayed");
                    }
                }
                using(var smaller=pool.Rent(1280,720,1280*4))
                {
                    Require(smaller.Pixels.Length==1280*720*4,"a resolution switch returned a buffer with the wrong size");
                    pool.Stop();
                    smaller.Dispose();
                    using(var afterStop=pool.Rent(1280,720,1280*4))
                        Require(!ReferenceEquals(smaller.Pixels,afterStop.Pixels),"a stopped engine kept a spare pixel buffer");
                }
            }
        }

        private static void RunNativeRustDeskPerformanceChecks()
        {
            Test("native pointer movement coalesces without crossing input barriers",NativeRustDeskCommandQueueCheck);
            Test("native frames reuse only buffers that are no longer in use",NativeRustDeskFramePoolCheck);
        }
    }
}
