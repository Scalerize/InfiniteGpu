using Vortice.Vulkan;
using System.Runtime.InteropServices;
using static InfiniteGPU.Mobile.Diagnostics.Vulkan.VulkanProbe;

namespace InfiniteGPU.Mobile.Diagnostics.Vulkan;

/// <summary>Serial dispatches on one bounded pipeline. All handles belong to the calling Vulkan worker.</summary>
internal static unsafe class VulkanDispatch
{
    private const ulong FenceTimeoutNs = 5_000_000_000;

    internal static T Run<T>(VkDeviceApi vk, VkPhysicalDeviceMemoryProperties properties,
        uint family, VulkanProgram<T> program, ulong limit, Func<bool> canRun, string renderer, string description)
    {
        VkBuffer buffer = default;
        VkDeviceMemory memory = default;
        VkDescriptorSetLayout layout = default;
        VkDescriptorPool descriptors = default;
        VkPipelineLayout pipelineLayout = default;
        VkPipeline pipeline = default;
        VkCommandPool commands = default;
        VkFence fence = default;
        void* mapping = null;
        ulong bytes = (ulong)program.Bytes;
        try
        {
            vk.vkGetDeviceQueue(family, 0, out var queue);
            if (queue.IsNull) throw new VulkanProbeException("File de calcul indisponible.");
            var info = new VkBufferCreateInfo { size = bytes, usage = VkBufferUsageFlags.StorageBuffer };
            Check(vk.vkCreateBuffer(&info, out var createdBuffer), "tampon");
            buffer = createdBuffer;
            memory = Allocate(vk, properties, buffer, bytes, limit);
            Check(vk.vkBindBufferMemory(buffer, memory, 0), "liaison mémoire");
            void* address = null;
            Check(vk.vkMapMemory(memory, 0, bytes, 0, &address), "accès mémoire");
            mapping = address;
            if (mapping is null) throw new VulkanProbeException("Mémoire inaccessible.");

            layout = CreateLayout(vk);
            descriptors = CreateDescriptors(vk);
            var set = BindBuffer(vk, layout, descriptors, buffer, bytes);
            var layoutInfo = new VkPipelineLayoutCreateInfo { setLayoutCount = 1, pSetLayouts = &layout };
            Check(vk.vkCreatePipelineLayout(&layoutInfo, out var createdLayout), "interface de calcul");
            pipelineLayout = createdLayout;
            pipeline = CreatePipeline(vk, pipelineLayout, program.Code);
            var poolInfo = new VkCommandPoolCreateInfo { queueFamilyIndex = family };
            Check(vk.vkCreateCommandPool(&poolInfo, out var pool), "commandes");
            commands = pool;
            var command = Record(vk, commands, pipeline, pipelineLayout, set, program.GroupsX, program.GroupsY);
            Check(vk.vkCreateFence(out var createdFence), "synchronisation");
            fence = createdFence;
            bool submitted = false;
            int thread = Environment.CurrentManagedThreadId;
            return program.Consume(new VulkanKernel(renderer, description, Invoke));

            byte[] Invoke(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right)
            {
                if (Environment.CurrentManagedThreadId != thread || mapping == null || !canRun())
                    throw new VulkanProbeException("Test GPU suspendu.");
                if (left.Length != program.LeftBytes || right.Length != program.RightBytes)
                    throw new InvalidDataException("Unexpected Vulkan input extent.");
                var storage = new Span<byte>(mapping, program.Bytes);
                left.CopyTo(storage);
                right.CopyTo(storage[left.Length..]);
                var output = storage[(left.Length + right.Length)..];
                MemoryMarshal.Cast<byte, float>(output).Fill(float.NaN);
                if (submitted)
                {
                    var completed = fence;
                    Check(vk.vkResetFences(1, &completed), "réarmement de clôture");
                }
                Submit(vk, queue, command, fence);
                submitted = true;
                return output.ToArray();
            }
        }
        finally
        {
            if (fence.IsNotNull) vk.vkDestroyFence(fence);
            if (commands.IsNotNull) vk.vkDestroyCommandPool(commands);
            if (pipeline.IsNotNull) vk.vkDestroyPipeline(pipeline);
            if (pipelineLayout.IsNotNull) vk.vkDestroyPipelineLayout(pipelineLayout);
            if (descriptors.IsNotNull) vk.vkDestroyDescriptorPool(descriptors);
            if (layout.IsNotNull) vk.vkDestroyDescriptorSetLayout(layout);
            if (mapping is not null) vk.vkUnmapMemory(memory);
            mapping = null;
            if (buffer.IsNotNull) vk.vkDestroyBuffer(buffer);
            if (memory.IsNotNull) vk.vkFreeMemory(memory);
        }
    }

    private static VkDeviceMemory Allocate(VkDeviceApi vk, VkPhysicalDeviceMemoryProperties properties, VkBuffer buffer,
        ulong bytes, ulong limit)
    {
        vk.vkGetBufferMemoryRequirements(buffer, out var requirements);
        if (requirements.size < bytes || requirements.size > limit ||
            properties.memoryTypeCount > 32 || properties.memoryHeapCount > 16)
            throw new VulkanProbeException("Contraintes mémoire incompatibles.");
        // Host-coherent memory avoids platform-dependent cache flush alignment and staging copies.
        const VkMemoryPropertyFlags coherent = VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent;
        for (int i = 0; i < properties.memoryTypeCount; i++)
        {
            if ((requirements.memoryTypeBits & (1u << i)) == 0 ||
                (properties.memoryTypes[i].propertyFlags & coherent) != coherent) continue;
            uint heap = properties.memoryTypes[i].heapIndex;
            if (heap >= properties.memoryHeapCount || properties.memoryHeaps[(int)heap].size < requirements.size) continue;
            var info = new VkMemoryAllocateInfo { allocationSize = requirements.size, memoryTypeIndex = (uint)i };
            Check(vk.vkAllocateMemory(&info, out var memory), "allocation");
            return memory;
        }
        throw new VulkanProbeException("Aucune mémoire GPU partagée cohérente.");
    }

    private static VkDescriptorSetLayout CreateLayout(VkDeviceApi vk)
    {
        var binding = new VkDescriptorSetLayoutBinding
        {
            descriptorType = VkDescriptorType.StorageBuffer, descriptorCount = 1, stageFlags = VkShaderStageFlags.Compute
        };
        var info = new VkDescriptorSetLayoutCreateInfo { bindingCount = 1, pBindings = &binding };
        Check(vk.vkCreateDescriptorSetLayout(&info, out var layout), "interface du tampon");
        return layout;
    }

    private static VkDescriptorPool CreateDescriptors(VkDeviceApi vk)
    {
        var size = new VkDescriptorPoolSize { type = VkDescriptorType.StorageBuffer, descriptorCount = 1 };
        var info = new VkDescriptorPoolCreateInfo { maxSets = 1, poolSizeCount = 1, pPoolSizes = &size };
        Check(vk.vkCreateDescriptorPool(&info, out var pool), "descripteurs");
        return pool;
    }

    private static VkDescriptorSet BindBuffer(VkDeviceApi vk, VkDescriptorSetLayout layout, VkDescriptorPool pool,
        VkBuffer buffer, ulong bytes)
    {
        var info = new VkDescriptorSetAllocateInfo { descriptorPool = pool, descriptorSetCount = 1, pSetLayouts = &layout };
        VkDescriptorSet set;
        Check(vk.vkAllocateDescriptorSets(&info, &set), "réservation du descripteur");
        var storage = new VkDescriptorBufferInfo { buffer = buffer, range = bytes };
        var write = new VkWriteDescriptorSet
        {
            dstSet = set, descriptorCount = 1, descriptorType = VkDescriptorType.StorageBuffer, pBufferInfo = &storage
        };
        vk.vkUpdateDescriptorSets(1, &write, 0, null);
        return set;
    }

    private static VkPipeline CreatePipeline(VkDeviceApi vk, VkPipelineLayout layout, uint[] program)
    {
        fixed (uint* code = program)
        {
            var moduleInfo = new VkShaderModuleCreateInfo { codeSize = (nuint)(program.Length * sizeof(uint)), pCode = code };
            Check(vk.vkCreateShaderModule(&moduleInfo, out var shader), "module SPIR-V");
            try
            {
                fixed (byte* entry = "main\0"u8)
                {
                    var info = new VkComputePipelineCreateInfo
                    {
                        layout = layout, basePipelineIndex = -1,
                        stage = new VkPipelineShaderStageCreateInfo
                        {
                            stage = VkShaderStageFlags.Compute, module = shader, pName = entry
                        }
                    };
                    VkPipeline pipeline;
                    Check(vk.vkCreateComputePipelines(default, 1, &info, &pipeline), "compilation GPU");
                    return pipeline;
                }
            }
            finally { vk.vkDestroyShaderModule(shader); }
        }
    }

    private static VkCommandBuffer Record(VkDeviceApi vk, VkCommandPool pool, VkPipeline pipeline,
        VkPipelineLayout layout, VkDescriptorSet set, uint groupsX, uint groupsY)
    {
        var info = new VkCommandBufferAllocateInfo
        {
            commandPool = pool, level = VkCommandBufferLevel.Primary, commandBufferCount = 1
        };
        VkCommandBuffer command;
        Check(vk.vkAllocateCommandBuffers(&info, &command), "réservation de commandes");
        Check(vk.vkBeginCommandBuffer(command, (VkCommandBufferUsageFlags)0), "début de calcul");
        var input = new VkMemoryBarrier { srcAccessMask = VkAccessFlags.HostWrite, dstAccessMask = VkAccessFlags.ShaderRead };
        vk.vkCmdPipelineBarrier(command, VkPipelineStageFlags.Host, VkPipelineStageFlags.ComputeShader, 0, 1, &input, 0, null, 0, null);
        vk.vkCmdBindPipeline(command, VkPipelineBindPoint.Compute, pipeline);
        vk.vkCmdBindDescriptorSets(command, VkPipelineBindPoint.Compute, layout, 0, 1, &set, 0, null);
        vk.vkCmdDispatch(command, groupsX, groupsY, 1);
        var output = new VkMemoryBarrier { srcAccessMask = VkAccessFlags.ShaderWrite, dstAccessMask = VkAccessFlags.HostRead };
        vk.vkCmdPipelineBarrier(command, VkPipelineStageFlags.ComputeShader, VkPipelineStageFlags.Host, 0, 1, &output, 0, null, 0, null);
        Check(vk.vkEndCommandBuffer(command), "fin de calcul");
        return command;
    }

    private static void Submit(VkDeviceApi vk, VkQueue queue, VkCommandBuffer command, VkFence fence)
    {
        var submit = new VkSubmitInfo { commandBufferCount = 1, pCommandBuffers = &command };
        Check(vk.vkQueueSubmit(queue, 1, &submit, fence), "envoi au GPU");
        var result = vk.vkWaitForFences(1, &fence, VkBool32.True, FenceTimeoutNs);
        if (result is not (VkResult.Success or VkResult.ErrorDeviceLost))
        {
            // A timeout does not cancel submitted commands. Wait on this worker only,
            // never tearing down handles while the GPU might still access them.
            VkResult idle;
            do
            {
                idle = vk.vkDeviceWaitIdle();
                if (idle is not (VkResult.Success or VkResult.ErrorDeviceLost)) Thread.Sleep(100);
            } while (idle is not (VkResult.Success or VkResult.ErrorDeviceLost));
        }
        Check(result, "attente du GPU");
    }
}
